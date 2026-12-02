-- Reviewed against:
-- https://docs.github.com/en/copilot/concepts/prompting-and-context/copilot-memory
-- https://docs.github.com/en/code-security/concepts/code-scanning/ai-powered-security-detections
-- https://docs.github.com/en/copilot/how-tos/github-copilot-app/view-and-fix-security-alerts
-- https://code.visualstudio.com/docs/agents/run/automations
-- https://github.blog/changelog/2026-08-12-agent-plugins-1-0-in-vs-code-copilot-cli-and-the-copilot-app/
-- The source strings stay intact. Only canonical catalog entries and their derived links change.
DO $$
DECLARE
    v RECORD;
    v_source_id BIGINT;
    v_target_id BIGINT;
    v_product_id BIGINT;
    v_has_thumbnail BOOLEAN;
    v_changed_ids BIGINT[] := '{}';
BEGIN
    PERFORM pg_advisory_xact_lock(x'7465636868756201'::bigint);

    FOR v IN SELECT * FROM (VALUES
        ('GitHub Copilot', 'Shared memory', 'GitHub Copilot', 'Copilot Memory'),
        ('GitHub Copilot', 'GitHub security extension', 'GitHub Copilot app', 'Copilot app Security canvas'),
        ('GitHub Advanced Security', 'AI Scan', 'GitHub Code Security', 'AI Scan'),
        ('GitHub Copilot', 'AI Scan', 'GitHub Code Security', 'AI Scan'),
        ('GitHub Copilot', 'Agentic Autofix', 'GitHub Code Security', 'Agentic Autofix'),
        ('GitHub Copilot', 'Local automations', 'Visual Studio Code', 'Local automations'),
        ('GitHub Copilot CLI', 'Plugins', 'GitHub Copilot', 'Plugins'),
        ('GitHub Copilot', 'Plugin management', 'GitHub Copilot', 'Plugins'),
        ('GitHub Copilot CLI', 'Settings dashboard', 'GitHub Copilot CLI', 'Settings dialog')
    ) AS changes (source_product, source_feature, target_product, target_feature)
    LOOP
        SELECT f.id INTO v_source_id
        FROM product_features f JOIN products p ON p.id = f.product_id
        WHERE lower(p.name) = lower(v.source_product) AND lower(f.name) = lower(v.source_feature);
        IF v_source_id IS NULL THEN
            CONTINUE;
        END IF;

        SELECT id INTO v_product_id FROM products WHERE lower(name) = lower(v.target_product);
        IF v_product_id IS NULL THEN
            RAISE EXCEPTION 'Cannot correct feature %: target product % is missing', v.source_feature, v.target_product;
        END IF;
        SELECT id INTO v_target_id FROM product_features
        WHERE product_id = v_product_id AND lower(name) = lower(v.target_feature);

        IF v_target_id IS NULL OR v_target_id = v_source_id THEN
            v_target_id := v_source_id;
            UPDATE product_features SET product_id = v_product_id, name = v.target_feature, updated_at = NOW()
            WHERE id = v_source_id;
        ELSE
            SELECT EXISTS (
                SELECT 1 FROM product_feature_content WHERE feature_id = v_target_id AND is_thumbnail
            ) INTO v_has_thumbnail;

            INSERT INTO product_feature_content (feature_id, collection_name, item_slug, is_thumbnail, sort_order)
            SELECT v_target_id, collection_name, item_slug, is_thumbnail AND NOT v_has_thumbnail, sort_order
            FROM product_feature_content WHERE feature_id = v_source_id
            ON CONFLICT (feature_id, collection_name, item_slug) DO UPDATE
            SET is_thumbnail = product_feature_content.is_thumbnail OR EXCLUDED.is_thumbnail;

            INSERT INTO product_feature_aliases (feature_id, alias)
            SELECT v_target_id, alias FROM product_feature_aliases
            WHERE feature_id = v_source_id AND lower(alias) <> lower(v.target_feature)
            ON CONFLICT DO NOTHING;

            UPDATE product_features k
            SET description = CASE
                    WHEN btrim(d.description) = '' OR strpos(k.description, d.description) > 0 THEN k.description
                    ELSE concat_ws(E'\n\n', NULLIF(k.description, ''), d.description)
                END,
                release_date = COALESCE(k.release_date, d.release_date),
                updated_at = NOW()
            FROM product_features d WHERE k.id = v_target_id AND d.id = v_source_id;
        END IF;

        -- Preserve catalog-authored events and raw source names, including when moving to another product.
        UPDATE content_timeline_events
        SET feature_id = v_target_id,
            product_id = CASE WHEN product_id IN (SELECT product_tree_ids(v_product_id))
                              THEN product_id ELSE v_product_id END
        WHERE feature_id = v_source_id;

        IF v_target_id <> v_source_id THEN
            DELETE FROM product_features WHERE id = v_source_id;
        END IF;
        IF lower(v.source_feature) <> lower(v.target_feature) THEN
            INSERT INTO product_feature_aliases (feature_id, alias)
            VALUES (v_target_id, v.source_feature) ON CONFLICT DO NOTHING;
        END IF;
        v_changed_ids := array_append(v_changed_ids, v_target_id);
    END LOOP;

    -- Resolve each affected article name pair once, without rewriting the AI's original classifications.
    WITH names AS (
        SELECT lower(name) AS name FROM product_features WHERE id = ANY(v_changed_ids)
        UNION SELECT lower(alias) FROM product_feature_aliases WHERE feature_id = ANY(v_changed_ids)
    ),
    pairs AS MATERIALIZED (
        SELECT DISTINCT product_name, feature_name FROM content_item_products
        WHERE lower(feature_name) IN (SELECT name FROM names)
           OR lower(product_name) IN (SELECT name FROM names)
    ),
    resolved AS (
        SELECT pair.product_name, pair.feature_name, r.out_product_id
        FROM pairs pair CROSS JOIN LATERAL resolve_event_catalog(pair.product_name, pair.feature_name) r
    )
    UPDATE content_item_products l SET product_id = r.out_product_id
    FROM resolved r WHERE (l.product_name, l.feature_name) = (r.product_name, r.feature_name)
      AND l.product_id IS DISTINCT FROM r.out_product_id;

    WITH names AS (
        SELECT lower(name) AS name FROM product_features WHERE id = ANY(v_changed_ids)
        UNION SELECT lower(alias) FROM product_feature_aliases WHERE feature_id = ANY(v_changed_ids)
    ),
    resolved AS (
        SELECT e.id, r.out_product_id, r.out_feature_id
        FROM content_timeline_events e CROSS JOIN LATERAL resolve_event_catalog(e.product, e.feature) r
        WHERE e.feature_id IS NULL AND e.extracted_from <> 'catalog'
          AND (lower(e.feature) IN (SELECT name FROM names) OR lower(e.product) IN (SELECT name FROM names))
          AND r.out_feature_id = ANY(v_changed_ids)
    )
    UPDATE content_timeline_events e SET product_id = r.out_product_id, feature_id = r.out_feature_id
    FROM resolved r WHERE e.id = r.id;

    UPDATE product_features f SET description = details.description, updated_at = NOW()
    FROM (VALUES
        ('GitHub Copilot', 'Copilot Memory', 'Remembers reusable repository facts and coding preferences across Copilot sessions.'),
        ('GitHub Copilot', 'Session continuity', 'Continue the same cloud agent session across supported Copilot clients while the agent keeps working.'),
        ('GitHub Copilot app', 'Copilot app Security canvas', 'View code scanning alerts and investigate or fix them in the Copilot app through the GitHub security extension.'),
        ('GitHub Code Security', 'AI Scan', 'AI-powered code scanning detections for pull requests, complementing CodeQL coverage without requiring a Copilot license.'),
        ('GitHub Code Security', 'Agentic Autofix', 'Assign code scanning alerts to the Copilot cloud agent to implement fixes, validate them with CodeQL, and open pull requests.'),
        ('Visual Studio Code', 'Local automations', 'Run scheduled agent tasks on the local development machine using its workspace and tools.'),
        ('GitHub Copilot', 'Plugins', 'Install and manage agent plugins that package skills and tools across supported Copilot clients.'),
        ('GitHub Copilot CLI', 'Settings dialog', 'Browse, search, edit, and reset Copilot CLI configuration with the /settings command.'),
        ('GitHub Copilot', 'Cloud sandboxes', 'Run agent sessions in isolated, ephemeral environments hosted by GitHub.'),
        ('GitHub Copilot', 'Conversation context', 'Use Slack and Microsoft Teams messages, attachments, and thread history as context for Copilot cloud agent work.'),
        ('GitHub Copilot', 'Copilot impact dashboard', 'View Copilot adoption cohorts, usage trends, and impact metrics as an organization owner or enterprise administrator.'),
        ('GitHub Copilot', 'Interactive canvases', 'Inspect and steer agent work through structured, editable work surfaces alongside the conversation.')
    ) AS details (product, feature, description)
    WHERE f.product_id = (SELECT id FROM products WHERE name = details.product)
      AND f.name = details.feature AND btrim(f.description) = '';
END;
$$;
