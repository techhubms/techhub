-- Catalog-authored events have explicitly curated product and feature links. Keep those links during later relinks;
-- restore a deleted source product from the preserved feature's owner, and resolve events without a feature link.
CREATE OR REPLACE FUNCTION relink_timeline_events(p_collection TEXT DEFAULT NULL, p_slug TEXT DEFAULT NULL) RETURNS VOID
LANGUAGE sql AS $$
    WITH resolved AS (
        SELECT e.id,
               CASE WHEN e.extracted_from = 'catalog' AND e.feature_id IS NOT NULL
                    THEN COALESCE(e.product_id, f.product_id)
                    ELSE r.out_product_id END AS out_product_id,
               CASE WHEN e.extracted_from = 'catalog' AND e.feature_id IS NOT NULL
                    THEN e.feature_id
                    ELSE r.out_feature_id END AS out_feature_id
        FROM content_timeline_events e
        LEFT JOIN product_features f ON f.id = e.feature_id
        LEFT JOIN LATERAL resolve_event_catalog(e.product, e.feature) r
          ON e.extracted_from <> 'catalog' OR e.feature_id IS NULL
        WHERE (p_collection IS NULL OR e.collection_name = p_collection)
          AND (p_slug IS NULL OR e.item_slug = p_slug)
    )
    UPDATE content_timeline_events e
    SET product_id = r.out_product_id, feature_id = r.out_feature_id
    FROM resolved r
    WHERE e.id = r.id
      AND (e.product_id IS DISTINCT FROM r.out_product_id OR e.feature_id IS DISTINCT FROM r.out_feature_id);
$$;
