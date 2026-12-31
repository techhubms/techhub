-- ============================================================
-- 070: The Microsoft ISE Developer Blog was renamed to Microsoft Frontier Company Engineering
-- - Points the feed at its new address (the old one answers 404) and renames it
-- - Moves the stored posts to their new address: the old links answer 404 too, and a post is recognized by its address,
--   so without this every post in the feed would be processed a second time
-- ============================================================

-- The name is a foreign key of content_items and processed_urls with ON UPDATE CASCADE, so those rows follow.
UPDATE rss_feed_configs f
SET name             = 'Microsoft Frontier Company Engineering Blog',
    url              = 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/feed/',
    last_check_error = NULL,
    updated_at       = NOW()
WHERE f.url IN (
    'https://devblogs.microsoft.com/ise/feed/',
    'https://devblogs.microsoft.com/frontier-engineering/feed/',
    'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/feed/'
)
  AND NOT EXISTS (
    SELECT 1 FROM rss_feed_configs other
    WHERE other.id <> f.id
      AND (other.name = 'Microsoft Frontier Company Engineering Blog'
        OR other.url = 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/feed/')
  );

-- Addresses are unique, so a post that is already stored at its new address keeps both rows.
UPDATE content_items c
SET external_url = regexp_replace(c.external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/')
WHERE c.external_url ~ '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/'
  AND NOT EXISTS (
    SELECT 1 FROM content_items other
    WHERE other.external_url = regexp_replace(c.external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/')
  );

UPDATE processed_urls p
SET external_url = regexp_replace(p.external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/')
WHERE p.external_url ~ '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/'
  AND NOT EXISTS (
    SELECT 1 FROM processed_urls other
    WHERE other.external_url = regexp_replace(p.external_url, '^https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/')
  );

-- Links and images inside articles and roundups. content_hash is left as it is: the article itself did not change.
UPDATE content_items
SET content = regexp_replace(content, 'https://devblogs\.microsoft\.com/(ise|frontier-engineering)/', 'https://devblogs.microsoft.com/microsoft-frontier-company-engineering/', 'g')
WHERE content ~ 'https://devblogs\.microsoft\.com/(ise|frontier-engineering)/';
