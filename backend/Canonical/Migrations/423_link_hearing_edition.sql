-- The hearing archive links each participant and the affiliation to the public
-- edition. Its captured copy has a revision suffix and a different database id.
DO $migration$
BEGIN
    IF to_regclass('ingestion.senate_hearing_collection') IS NULL THEN RETURN; END IF;

    CREATE OR REPLACE FUNCTION ingestion.hearing_locator(edition uuid, evidence bigint, category text)
    RETURNS text LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    BEGIN
        IF NOT ingestion.hearing_is_admitted(edition) THEN RETURN NULL; END IF;
        RETURN (
            WITH candidates AS MATERIALIZED (
                SELECT r.observation_id, p.observation_id AS person_id, g.observation_id AS org_id, r.affiliation_hearing_on
                FROM ingestion.position_observation r
                JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (r.batch_id, r.person_key)
                JOIN ingestion.organization_observation g ON (g.batch_id, g.source_entity_id) = (r.batch_id, r.organization_key)
                WHERE r.batch_id = edition AND r.affiliation_identity_role IS NOT NULL
                  AND r.temporal_status = 'unknown' AND r.effective_from IS NULL AND r.effective_to IS NULL
                  AND evidence = CASE category WHEN 'position' THEN r.observation_id
                      WHEN 'person' THEN p.observation_id WHEN 'organization' THEN g.observation_id END
            )
            SELECT role.locator
            FROM candidates r
            JOIN ingestion.observation_document link ON link.observation_id = r.observation_id
            JOIN ingestion.document article ON article.id = link.document_id
            CROSS JOIN LATERAL (
                SELECT locator, observed_on, document_id
                FROM ingestion.observation_visible_at_source WHERE id = r.observation_id LIMIT 1
            ) role
            JOIN ingestion.document capture ON capture.id = role.document_id
            JOIN knowledge.document_analysis_binding proof ON proof.admitted_batch_id = edition
            WHERE (r.affiliation_hearing_on IS NULL OR r.affiliation_hearing_on <= role.observed_on)
              AND article.version = proof.document_version
              AND (article.source, article.external_id, article.sha256, article.url, article.producer, article.title, article.license)
                = (capture.source, capture.external_id, capture.sha256, capture.url, capture.producer, capture.title, capture.license)
              AND 2 = (
                  SELECT count(*) FROM unnest(ARRAY[r.person_id, r.org_id]) id
                  JOIN ingestion.observation_document doc ON doc.observation_id = id.id AND doc.document_id = link.document_id
                  CROSS JOIN LATERAL (SELECT 1 FROM ingestion.observation_visible_at_source o WHERE o.id = id.id LIMIT 1) endpoint
              )
            ORDER BY r.observation_id LIMIT 1
        );
    END
    $$;
END
$migration$;
