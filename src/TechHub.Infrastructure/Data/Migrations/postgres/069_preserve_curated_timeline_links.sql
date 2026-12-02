-- Catalog-authored events have explicitly curated product and feature links. Keep those links during later relinks;
-- events whose feature link was removed can still be resolved again from their source names.
CREATE OR REPLACE FUNCTION relink_timeline_events(p_collection TEXT DEFAULT NULL, p_slug TEXT DEFAULT NULL) RETURNS VOID
LANGUAGE sql AS $$
    WITH resolved AS (
        SELECT e.id, r.out_product_id, r.out_feature_id
        FROM content_timeline_events e
        CROSS JOIN LATERAL resolve_event_catalog(e.product, e.feature) r
        WHERE (p_collection IS NULL OR e.collection_name = p_collection)
          AND (p_slug IS NULL OR e.item_slug = p_slug)
          AND (e.extracted_from <> 'catalog' OR e.feature_id IS NULL)
    )
    UPDATE content_timeline_events e
    SET product_id = r.out_product_id, feature_id = r.out_feature_id
    FROM resolved r
    WHERE e.id = r.id
      AND (e.product_id IS DISTINCT FROM r.out_product_id OR e.feature_id IS DISTINCT FROM r.out_feature_id);
$$;
