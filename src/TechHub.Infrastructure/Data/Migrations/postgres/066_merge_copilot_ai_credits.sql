-- AI credits are the unit of Copilot's token-based billing, not another feature card.
-- Keep the billing feature's identity and curated metadata; retain credit names as aliases.
DO $$
DECLARE
    v_keep_id BIGINT;
    v_drop_id BIGINT;
    v_has_thumbnail BOOLEAN;
BEGIN
    -- Same transaction-scoped catalog lock as CatalogRelink.
    PERFORM pg_advisory_xact_lock(x'7465636868756201'::bigint);

    SELECT f.id INTO v_keep_id
    FROM product_features f JOIN products p ON p.id = f.product_id
    WHERE lower(p.name) = 'github copilot' AND lower(f.name) = 'token-based billing';

    SELECT f.id INTO v_drop_id
    FROM product_features f JOIN products p ON p.id = f.product_id
    WHERE lower(p.name) = 'github copilot' AND lower(f.name) = 'ai credits';

    IF v_keep_id IS NULL THEN
        IF v_drop_id IS NOT NULL THEN
            RAISE EXCEPTION 'Cannot merge Copilot AI credits: Token-based billing is missing';
        END IF;
        RETURN;
    END IF;

    IF v_drop_id IS NOT NULL THEN
        SELECT EXISTS (
            SELECT 1 FROM product_feature_content WHERE feature_id = v_keep_id AND is_thumbnail
        ) INTO v_has_thumbnail;

        INSERT INTO product_feature_content (feature_id, collection_name, item_slug, is_thumbnail, sort_order)
        SELECT v_keep_id, collection_name, item_slug, is_thumbnail AND NOT v_has_thumbnail, sort_order
        FROM product_feature_content WHERE feature_id = v_drop_id
        ON CONFLICT (feature_id, collection_name, item_slug) DO UPDATE
        SET is_thumbnail = product_feature_content.is_thumbnail OR EXCLUDED.is_thumbnail;

        INSERT INTO product_feature_aliases (feature_id, alias)
        SELECT v_keep_id, alias FROM product_feature_aliases
        WHERE feature_id = v_drop_id AND lower(alias) <> 'token-based billing'
        ON CONFLICT DO NOTHING;

        UPDATE product_features k
        SET description = CASE
                WHEN btrim(d.description) = '' OR strpos(k.description, d.description) > 0 THEN k.description
                ELSE concat_ws(E'\n\n', NULLIF(k.description, ''), d.description)
            END,
            release_date = COALESCE(k.release_date, d.release_date),
            updated_at = NOW()
        FROM product_features d WHERE k.id = v_keep_id AND d.id = v_drop_id;

        -- Move curated events too, without rewriting the product/feature names quoted by the source.
        UPDATE content_timeline_events SET feature_id = v_keep_id WHERE feature_id = v_drop_id;
        DELETE FROM product_features WHERE id = v_drop_id;
    END IF;

    INSERT INTO product_feature_aliases (feature_id, alias)
    VALUES (v_keep_id, 'AI credits'), (v_keep_id, 'AI credit'), (v_keep_id, 'GitHub AI credits')
    ON CONFLICT DO NOTHING;

    -- Both features belong to Copilot, so article product IDs do not change.
    -- Article feature matches resolve dynamically through the aliases above.
END;
$$;
