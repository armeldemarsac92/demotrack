-- A hearing list is evidence of an affiliation at the hearing, never a period of employment.
-- The compact installation has no restored parliamentary hearings.
DO $migration$
BEGIN
    IF to_regclass('ingestion.senate_hearing_collection') IS NULL THEN
        CREATE VIEW read_model.hearing AS SELECT NULL::bigint AS observation_id, NULL::date AS hearing_on WHERE false;
        RETURN;
    END IF;

    CREATE INDEX document_analysis_admitted_lookup ON knowledge.document_analysis_binding (admitted_batch_id)
        WHERE admitted_batch_id IS NOT NULL;

    CREATE FUNCTION ingestion.hearing_is_admitted(edition uuid)
    RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET join_collapse_limit = 1 SET plan_cache_mode = force_generic_plan AS $$
    BEGIN
        RETURN EXISTS (
            SELECT FROM ingestion.senate_hearing_collection c
            JOIN ingestion.batch b ON b.id = c.batch_id
            JOIN ingestion.source_scope s ON (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision)
            JOIN knowledge.scope_projection p ON (p.source, p.scope, p.revision) = (s.source, s.scope, s.revision)
            JOIN knowledge.document_analysis_binding proof ON proof.admitted_batch_id = b.id
            JOIN knowledge.document_analysis_attempt a ON a.id = proof.attempt_id
            JOIN ingestion.document i ON (i.source, i.id) = (b.source, proof.input_document_id)
            JOIN ingestion.document d ON (d.source, d.id) = (b.source, b.document_id)
            WHERE starts_with(current_database(), 'demotrack_qualification_')
              AND c.batch_id = edition AND c.mode = 'catalogue' AND proof.admitted_at IS NOT NULL AND proof.catalogue_observation_id IS NULL
              AND (proof.kind, proof.request_key, proof.input_revision) = (b.source, b.publication_scope, i.id)
              AND a.status = 'response_received' AND a.contract_version = 'senate-hearing-affiliations-v3'
              AND i.external_id = b.publication_scope AND d.external_id = i.external_id
              AND i.producer = 'Sénat' AND i.title = d.title AND i.license <> ''
              AND proof.document_version = a.contract_version || ':' || right(proof.document_version, 10)
              AND b.publication_scope = split_part(i.url, '/', 5) || ':hearings'
              AND c.selector = format('https://www.senat.fr/rap/%1$s/%1$s.html', split_part(i.url, '/', 5))
              AND i.version = 'analysis-input:' || proof.document_version
              AND d.version = proof.document_version || ':capture:' || b.revision
              AND (i.sha256, d.sha256, i.url, i.license, i.producer) = (proof.document_sha256, proof.document_sha256, d.url, d.license, d.producer)
              AND proof.document_aliases @> ARRAY[d.url, c.selector]
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal w WHERE w.source = b.source
                    AND (w.external_id = ANY(ARRAY[b.publication_scope, i.version, proof.document_version, i.sha256])
                        OR (w.scope = 'document' AND w.external_id = ANY(proof.document_aliases)))
              )
              -- Withdrawal of one line redacts the shared response. Other independently
              -- admitted lines stay public only while the same edition remains in force.
              AND (proof.withdrawn_at IS NULL OR (a.payload_redacted_at IS NOT NULL AND EXISTS (
                  SELECT FROM ingestion.withdrawal w JOIN ingestion.observation o
                      ON w.scope = 'observation' AND w.external_id IN (o.external_id, o.source_record_id)
                  WHERE w.source = b.source AND o.batch_id = b.id
              )))
        );
    END
    $$;

    CREATE VIEW read_model.hearing AS
    SELECT item.observation_id, item.affiliation_hearing_on AS hearing_on
    FROM ingestion.position_observation item
    JOIN ingestion.senate_hearing_collection c ON c.batch_id = item.batch_id AND c.mode = 'catalogue';

    CREATE FUNCTION ingestion.hearing_locator(edition uuid, evidence bigint, category text)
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
            CROSS JOIN LATERAL (SELECT locator, observed_on, document_id
                                FROM ingestion.observation_visible_at_source WHERE id = r.observation_id LIMIT 1) role
            WHERE (r.affiliation_hearing_on IS NULL OR r.affiliation_hearing_on <= role.observed_on)
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation_document linked
                  WHERE linked.observation_id IN (r.observation_id, r.person_id, r.org_id)
                    AND linked.document_id <> role.document_id
              )
              AND 2 = (
                  SELECT count(*) FROM unnest(ARRAY[r.person_id, r.org_id]) id
                  CROSS JOIN LATERAL (SELECT 1 FROM ingestion.observation_visible_at_source o WHERE o.id = id.id LIMIT 1) endpoint
              )
            ORDER BY r.observation_id LIMIT 1
        );
    END
    $$;

    -- Reuse the current withdrawal filters and scope checks without altering
    -- their dependencies. An orphaned speaker cannot retain a retired locator.
    EXECUTE format($view$
        CREATE OR REPLACE VIEW ingestion.public_observation AS
        SELECT * FROM (
            SELECT id, batch_id, external_id, source_record_id, kind,
                   CASE WHEN EXISTS (
                       SELECT FROM ingestion.senate_hearing_collection c
                       WHERE c.batch_id = o.batch_id AND c.mode = 'catalogue'
                   ) OR EXISTS (
                       SELECT FROM knowledge.document_analysis_binding b
                       WHERE b.admitted_batch_id = o.batch_id AND b.document_version LIKE 'senate-hearing-affiliations-v3:%%'
                       OFFSET 0
                   ) THEN ingestion.hearing_locator(o.batch_id, o.id, o.kind)
                   ELSE locator END AS locator,
                   assertion_kind, visibility, observed_on, document_references
            FROM (%s) o
        ) supported WHERE locator IS NOT NULL
    $view$, rtrim(pg_get_viewdef('ingestion.public_observation'::regclass), E'; \n'));

    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT source, scope, revision, visible OR (scope <> '' AND EXISTS (
            SELECT FROM ingestion.senate_hearing_collection c JOIN ingestion.batch b ON b.id = c.batch_id
            WHERE c.mode = 'catalogue' AND (b.source, b.publication_scope, b.revision) = (p.source, p.scope, p.revision)
              AND ingestion.hearing_is_admitted(c.batch_id)
        )) AS visible
        FROM (%s) p
    $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass), E'; \n'));
END
$migration$;
