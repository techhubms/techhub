-- Curated milestones from the original official announcement articles, not tutorial/video publication dates.
-- Do not create orphan events when an article is absent, overwrite extraction, or set release-date overrides.
DO $$
BEGIN
    PERFORM pg_advisory_xact_lock(x'7465636868756201'::bigint);

    INSERT INTO content_timeline_events
        (collection_name, item_slug, kind, product, feature, description, event_date, date_precision,
         date_source, quote, extracted_from, product_id, feature_id)
    SELECT ci.collection_name, ci.slug, v.kind, p.name, f.name, v.description, v.event_date::date,
           'day', 'publication', v.quote, 'catalog', p.id, f.id
    FROM (VALUES
        ('https://github.blog/changelog/2026-06-02-cloud-and-local-sandboxes-for-github-copilot-now-in-public-preview',
         'GitHub Copilot', 'Cloud sandboxes', 'preview', '2026-06-02',
         'Cloud sandboxes enter public preview for isolated Copilot agent execution hosted by GitHub.',
         'GitHub Copilot can now run inside secure, isolated sandboxes, both locally on your machine and in the cloud.'),
        ('https://github.blog/changelog/2026-06-02-expanded-technical-preview-availability-for-the-github-copilot-app',
         'GitHub Copilot', 'Interactive canvases', 'preview', '2026-06-02',
         'Interactive canvases are introduced in the expanded GitHub Copilot app technical preview.',
         'The headline addition is **canvases**, intended to make agent work visible and verifiable alongside chat.'),
        ('https://github.blog/changelog/2026-06-11-copilot-cli-configure-everything-from-one-place-with-settings',
         'GitHub Copilot CLI', 'Settings dialog', 'release', '2026-06-11',
         'Copilot CLI adds /settings as a unified interactive and scriptable configuration interface.',
         'GitHub Copilot CLI now has a unified, schema-driven home for configuration.'),
        ('https://github.blog/changelog/2026-07-10-agentic-autofix-for-code-scanning-alerts-in-public-preview',
         'GitHub Code Security', 'Agentic Autofix', 'preview', '2026-07-10',
         'Agentic Autofix enters public preview for code scanning alerts, using Copilot cloud agent to implement and validate fixes.',
         'Agentic autofix is now in public preview for code scanning alerts.'),
        ('https://github.blog/changelog/2026-07-22-new-copilot-usage-metrics-impact-dashboard',
         'GitHub Copilot', 'Copilot impact dashboard', 'launch', '2026-07-22',
         'The Copilot impact dashboard is released for enterprise administrators and organization owners.',
         'GitHub has released a new Copilot metrics impact dashboard for enterprise administrators and organization owners.'),
        ('https://github.blog/changelog/2026-09-25-updates-to-github-copilot-for-slack-and-microsoft-teams',
         'GitHub Copilot', 'Conversation context', 'release', '2026-09-25',
         'Copilot in Slack and Teams adds conversation artifacts and thread history as context during the integrations'' public preview.',
         'Copilot can now pull in more conversation artifacts as context:'),
        ('https://github.blog/changelog/2026-10-28-github-copilot-in-vs-code-universe-releases',
         'GitHub Copilot', 'Session continuity', 'release', '2026-10-28',
         'Cloud agent sessions can be continued across VS Code, the Copilot app, GitHub Mobile, github.com, and Copilot CLI.',
         'Session continuity lets developers start a cloud agent session from a phone, continue it in VS Code, and check on it from github.com while the agent keeps working.')
    ) AS v (url, product, feature, kind, event_date, description, quote)
    JOIN content_items ci ON rtrim(ci.external_url, '/') = v.url AND ci.collection_name <> 'roundups'
    JOIN products p ON p.name = v.product
    JOIN product_features f ON f.product_id = p.id AND f.name = v.feature
    WHERE NOT EXISTS (
        SELECT 1 FROM content_timeline_events e
        WHERE e.collection_name = ci.collection_name AND e.item_slug = ci.slug
          AND e.feature_id = f.id AND e.event_date = v.event_date::date AND e.kind = v.kind
    );
END;
$$;

-- Product/article views use content_item_products; append the curated event links without
-- changing metadata links or their classifier order.
WITH affected_articles AS (
    SELECT ci.collection_name, ci.slug
    FROM content_items ci
    WHERE rtrim(ci.external_url, '/') IN (
        'https://github.blog/changelog/2026-06-02-cloud-and-local-sandboxes-for-github-copilot-now-in-public-preview',
        'https://github.blog/changelog/2026-06-02-expanded-technical-preview-availability-for-the-github-copilot-app',
        'https://github.blog/changelog/2026-06-11-copilot-cli-configure-everything-from-one-place-with-settings',
        'https://github.blog/changelog/2026-07-10-agentic-autofix-for-code-scanning-alerts-in-public-preview',
        'https://github.blog/changelog/2026-07-22-new-copilot-usage-metrics-impact-dashboard',
        'https://github.blog/changelog/2026-09-25-updates-to-github-copilot-for-slack-and-microsoft-teams',
        'https://github.blog/changelog/2026-10-28-github-copilot-in-vs-code-universe-releases'
    )
),
existing_positions AS (
    SELECT collection_name, item_slug, MAX(position) AS last_position
    FROM content_item_products
    GROUP BY collection_name, item_slug
),
event_links AS (
    SELECT DISTINCT e.collection_name, e.item_slug, e.product, COALESCE(e.feature, '') AS feature, e.product_id
    FROM content_timeline_events e
    JOIN affected_articles a ON a.collection_name = e.collection_name AND a.slug = e.item_slug
    WHERE e.extracted_from = 'catalog'
      AND NOT EXISTS (
          SELECT 1 FROM content_item_products l
          WHERE l.collection_name = e.collection_name AND l.item_slug = e.item_slug
            AND l.product_name = e.product AND l.feature_name = COALESCE(e.feature, '')
      )
),
positioned_links AS (
    SELECT e.collection_name, e.item_slug, e.product, e.feature, e.product_id,
           COALESCE(p.last_position, -1) + ROW_NUMBER() OVER (
               PARTITION BY e.collection_name, e.item_slug ORDER BY e.product, e.feature
           )::int AS position
    FROM event_links e
    LEFT JOIN existing_positions p ON p.collection_name = e.collection_name AND p.item_slug = e.item_slug
)
INSERT INTO content_item_products
    (collection_name, item_slug, product_name, feature_name, position, product_id)
SELECT collection_name, item_slug, product, feature, position, product_id
FROM positioned_links
ON CONFLICT (collection_name, item_slug, product_name, feature_name) DO NOTHING;
