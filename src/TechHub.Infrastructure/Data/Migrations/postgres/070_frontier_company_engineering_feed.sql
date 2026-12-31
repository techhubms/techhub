-- ============================================================
-- 070: The Microsoft ISE Developer Blog was renamed to Microsoft Frontier Company Engineering
-- - Points the feed at its new address (the old one answers 404) and renames it
-- - Moves the stored posts to their new address: the old links answer 404 too, and a post is recognized by its address,
--   so without this every post in the feed would be processed a second time
-- The blog lived at /ise/ first and at /frontier-engineering/ after that. Addresses are unique, so when something is
-- stored at more than one of them only one row moves, and the others stay as they are.
-- ============================================================

-- The name is a foreign key of content_items and processed_urls with ON UPDATE CASCADE, so those rows follow.
UPDATE rss_feed_configs f
SET name             = 'Microsoft Frontier Company Engineering Blog',
    url              = 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/feed/',
    last_check_error = NULL,
    updated_at       = NOW()
WHERE f.id = (
    SELECT known.id
    FROM rss_feed_configs known
    JOIN (VALUES
        (1, 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/feed/'),
        (2, 'https://devblogs.microsoft.com/frontier-engineering/feed/'),
        (3, 'https://devblogs.microsoft.com/ise/feed/')
    ) AS address (preference, url) ON address.url = known.url
    ORDER BY address.preference
    LIMIT 1
)
  AND NOT EXISTS (
    SELECT 1 FROM rss_feed_configs other
    WHERE other.id <> f.id AND other.name = 'Microsoft Frontier Company Engineering Blog'
  );

WITH moved AS (
    SELECT DISTINCT ON (new_url) external_url, new_url
    FROM (
        SELECT external_url,
               regexp_replace(external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/') AS new_url
        FROM content_items
        WHERE external_url ~ '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/'
    ) old
    ORDER BY new_url, external_url
)
UPDATE content_items c
SET external_url = moved.new_url
FROM moved
WHERE c.external_url = moved.external_url
  AND NOT EXISTS (SELECT 1 FROM content_items other WHERE other.external_url = moved.new_url);

WITH moved AS (
    SELECT DISTINCT ON (new_url) external_url, new_url
    FROM (
        SELECT external_url,
               regexp_replace(external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/') AS new_url
        FROM processed_urls
        WHERE external_url ~ '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/'
    ) old
    ORDER BY new_url, external_url
)
UPDATE processed_urls p
SET external_url = moved.new_url
FROM moved
WHERE p.external_url = moved.external_url
  AND NOT EXISTS (SELECT 1 FROM processed_urls other WHERE other.external_url = moved.new_url);

-- Links and images inside articles and roundups. content_hash is left as it is: the article itself did not change.
UPDATE content_items
SET content = regexp_replace(content, 'https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/', 'g')
WHERE content ~ 'https://devblogs\.microsoft\.com/(ise|frontier-engineering)/';
