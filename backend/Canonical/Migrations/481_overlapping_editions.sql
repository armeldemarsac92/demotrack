-- Distinct receipts can attest to the same fact. The publication mode is
-- supplied by the adapter. It does not relax an observation's access rights.
ALTER TABLE ingestion.batch DROP CONSTRAINT batch_publication_mode_check;
DO $modes$
BEGIN
    IF EXISTS (SELECT FROM pg_attribute WHERE attrelid = 'ingestion.batch'::regclass
               AND attname = 'jorf_stock_article_base_id' AND NOT attisdropped) THEN
        ALTER TABLE ingestion.batch ADD CONSTRAINT batch_publication_mode_check
            CHECK (publication_mode IN ('snapshot', 'incremental', 'stock_articles', 'private_facts', 'restriction', 'overlapping'));
    ELSE
        ALTER TABLE ingestion.batch ADD CONSTRAINT batch_publication_mode_check
            CHECK (publication_mode IN ('snapshot', 'incremental', 'private_facts', 'restriction', 'overlapping'));
    END IF;
END;
$modes$;

ALTER TABLE ingestion.batch ADD CONSTRAINT overlapping_scope
    CHECK (publication_mode <> 'overlapping' OR (publication_scope <> '' AND native_publication));

-- Compatibility with the scoped receipts written before this migration.
UPDATE ingestion.batch SET publication_mode = 'overlapping'
WHERE source = 'jorf' AND native_publication AND starts_with(publication_scope, 'stock:')
  AND publication_mode = 'snapshot';

-- Historical archives, article selections and daily corrections shared
-- one unscoped projection. No one receipt can reconstruct this sequence.
CREATE VIEW ingestion.overlapping_edition AS
SELECT id, source, revision, publication_mode = 'overlapping' AS replayable
FROM ingestion.batch
WHERE publication_mode = 'overlapping'
   OR (source = 'jorf' AND publication_scope = '');

ALTER FUNCTION read_model.project_jorf_decisions(uuid) RENAME TO project_nominal_decisions;

-- Only the historical adapter interprets annual archive keys. Materialize
-- their links before the regular withdrawal triggers see the affected proofs.
DROP TRIGGER recheck_jorf_support ON ingestion.withdrawal;
DROP FUNCTION read_model.recheck_jorf_identity();
CREATE FUNCTION ingestion.map_jorf_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM ingestion.link_jorf_withdrawals(NULL, NEW.external_id);
    RETURN NULL;
END;
$$;

CREATE TRIGGER map_jorf_withdrawal AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source = 'jorf' AND NEW.scope = 'document')
EXECUTE FUNCTION ingestion.map_jorf_withdrawal();

CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawal(removed ingestion.withdrawal, include_direct boolean)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        WITH current AS MATERIALIZED (
            -- A document key can cover many observations in overlapping
            -- windows. Recheck each archive once, keeping individual proofs.
            SELECT live.id, CASE WHEN b.publication_mode = 'overlapping'
                                 AND removed.scope = 'document' THEN d.external_id END AS archive
            FROM knowledge.maintained_batch live
            JOIN ingestion.batch b ON b.id = live.id
            JOIN ingestion.document d ON d.id = b.document_id
            WHERE live.source = removed.source
        ), keys AS (
            SELECT current.id, removed.scope AS scope, removed.external_id AS key FROM current
            WHERE include_direct AND removed.scope = 'observation'
            UNION
            SELECT current.id, 'document', document.external_id
            FROM current JOIN ingestion.batch AS batch ON batch.id = current.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE removed.scope = 'document' AND (include_direct OR document.external_id <> removed.external_id)
              AND removed.external_id = ANY(ingestion.edition_keys(
                document.source, document.external_id, document.version, document.sha256, document.url))
            UNION
            SELECT current.id, CASE WHEN current.archive IS NULL THEN 'observation' ELSE 'document' END,
                   coalesce(current.archive, proof.external_id)
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM ingestion.document AS document
                JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
                WHERE removed.scope = 'document' AND document.source = removed.source
                  AND removed.external_id = ANY(ingestion.edition_keys(
                      document.source, document.external_id, document.version, document.sha256, document.url))
            ) AS alias
            JOIN ingestion.observation AS proof ON proof.id = alias.observation_id
            JOIN current ON current.id = proof.batch_id
        )
        SELECT array_agg(id) AS batches, scope, key FROM keys GROUP BY scope, key
    LOOP
        PERFORM knowledge.refresh_legal_units(affected.batches, NULL, affected.scope, affected.key);
        PERFORM knowledge.reconcile_mandates(affected.batches, affected.scope, affected.key);
    END LOOP;
END;
$$;

-- A representative is only a way to reach a proof. Switch to another live
-- edition of the same identity when this piece is withdrawn.
CREATE FUNCTION read_model.recheck_overlapping_identity() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM ingestion.overlapping_edition WHERE source = NEW.source AND replayable) THEN
        RETURN NULL;
    END IF;

    WITH affected AS MATERIALIZED (
        SELECT i.entity_id, i.observation_id
        FROM read_model.projected_identity i
        WHERE i.source = NEW.source AND (
            (NEW.scope = 'document' AND i.document_id IN (
                SELECT id FROM ingestion.withdrawn_document
                WHERE source = NEW.source AND withdrawal_key = NEW.external_id))
            OR (NEW.scope = 'observation' AND NEW.external_id IN (i.external_id, i.source_record_id))
            OR i.observation_id IN (SELECT observation_id FROM ingestion.observation_withdrawal_key
                                    WHERE scope = NEW.scope AND external_id = NEW.external_id)
        )
    )
    UPDATE read_model.projected_identity AS entry
    SET display_name = btrim(detail.display_name), normalized_name = detail.normalized_name,
        observation_id = other.id, external_id = other.external_id, source_record_id = other.source_record_id,
        revision = other.revision, document_id = other.document_id, document_key = other.document_key
    FROM affected
    CROSS JOIN LATERAL (
        SELECT proof.id, proof.external_id, proof.source_record_id, b.revision, b.document_id, d.external_id AS document_key
        FROM knowledge.identity_evidence e
        JOIN ingestion.public_observation proof ON proof.id = e.observation_id
        JOIN ingestion.batch b ON b.id = proof.batch_id
        JOIN read_model.directory_current_revision current ON (current.source, current.revision) = (b.source, b.revision)
        JOIN ingestion.document d ON d.id = b.document_id
        WHERE e.entity_id = affected.entity_id AND e.observation_id <> affected.observation_id
          AND b.publication_mode = 'overlapping'
        ORDER BY e.observation_id LIMIT 1
    ) AS other
    CROSS JOIN LATERAL (
        SELECT display_name, normalized_name FROM knowledge.identity_observation
        WHERE observation_id = other.id LIMIT 1
    ) AS detail
    WHERE entry.entity_id = affected.entity_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_overlapping_support AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW EXECUTE FUNCTION read_model.recheck_overlapping_identity();

CREATE OR REPLACE VIEW read_model.secondary_document_position AS
SELECT observation_id, primary_observation_id
FROM (
    SELECT reviewed.id AS observation_id,
           first_value(coalesce(native.observation_id, reviewed.id)) OVER (
               PARTITION BY s.source, s.scope, s.fact_key
               ORDER BY native.observation_id NULLS LAST, s.admitted_at, s.external_id
           ) AS primary_observation_id
    FROM knowledge.document_support s
    JOIN knowledge.scope_projection p ON (p.source, p.scope) = (s.source, s.scope)
    JOIN ingestion.batch b ON (b.source, b.revision) = (p.source, p.revision)
    JOIN ingestion.public_observation reviewed ON (reviewed.batch_id, reviewed.external_id) = (b.id, s.external_id)
    JOIN ingestion.position_observation detail ON detail.observation_id = reviewed.id
    LEFT JOIN LATERAL (
        SELECT origin.observation_id
        FROM ingestion.observation saved
        JOIN knowledge.source_projection current ON current.source = s.source
        JOIN ingestion.batch edition ON (edition.source, edition.revision) = (current.source, current.revision)
        JOIN ingestion.observation same_key ON (same_key.batch_id, same_key.external_id) = (edition.id, saved.external_id)
        CROSS JOIN LATERAL (
            SELECT observation_id, title FROM read_model.supported_position WHERE observation_id = same_key.id LIMIT 1
        ) origin
        JOIN ingestion.position_observation item ON item.observation_id = origin.observation_id
        LEFT JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id)
            = (item.batch_id, item.organization_key)
        WHERE s.reviewed_field_id IS NOT NULL AND saved.id = s.original_observation_id
          AND (item.person_key, same_key.source_record_id) = (detail.person_key, saved.source_record_id)
          AND origin.title = detail.title
          AND employer.display_name IS NOT DISTINCT FROM s.approved ->> 'Organization'
          AND (item.effective_from, item.effective_from_precision, item.effective_to, item.effective_to_precision)
              IS NOT DISTINCT FROM
              (detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision)
        LIMIT 1
    ) native ON true
    WHERE s.withdrawn_at IS NULL
) ranked
WHERE observation_id <> primary_observation_id
UNION ALL
SELECT candidate.observation_id, earlier.observation_id
FROM read_model.projected_position candidate
JOIN ingestion.overlapping_edition edition
  ON (edition.source, edition.revision) = (candidate.source, candidate.revision)
JOIN ingestion.position_observation detail ON detail.observation_id = candidate.observation_id
CROSS JOIN LATERAL (
    SELECT p.observation_id FROM read_model.projected_position p
    JOIN ingestion.overlapping_edition other ON (other.source, other.revision) = (p.source, p.revision)
    JOIN ingestion.position_observation prior ON prior.observation_id = p.observation_id
    CROSS JOIN LATERAL (
        SELECT FROM read_model.supported_position WHERE observation_id = p.observation_id LIMIT 1
    ) proof
    WHERE p.source = candidate.source AND p.person_id = candidate.person_id AND p.observation_id < candidate.observation_id
      AND p.external_id = candidate.external_id
      AND (p.organization_id, p.employer_person_id) IS NOT DISTINCT FROM
          (candidate.organization_id, candidate.employer_person_id)
      AND (prior.position_kind, prior.title, prior.temporal_status, prior.effective_from, prior.effective_to,
           prior.effective_from_precision, prior.effective_to_precision) IS NOT DISTINCT FROM
          (detail.position_kind, detail.title, detail.temporal_status, detail.effective_from, detail.effective_to,
           detail.effective_from_precision, detail.effective_to_precision)
    ORDER BY p.observation_id LIMIT 1
) earlier;

-- Check the support of this edge. An anti-join over every archive would
-- re-read all the equivalent positions to answer a single person's request.
DO $graph$
BEGIN
    IF to_regclass('read_model.consolidated_graph_position') IS NULL THEN
        CREATE OR REPLACE VIEW read_model.graph_relation AS
        SELECT e.*, e.relationship_type AS public_type, false AS corroborates
        FROM read_model.graph_edge e
        WHERE read_model.ordinary_graph_edge_is_public(e)
          AND NOT EXISTS (
              SELECT FROM read_model.secondary_document_position s
              WHERE e.fact_kind = 'position' AND s.observation_id = e.observation_id OFFSET 0)
          AND NOT EXISTS (
              SELECT FROM read_model.corporate_mandate_organization binding
              WHERE e.relationship_type = 'MANAGES' AND binding.position_observation_id = e.observation_id);
    ELSE
        CREATE OR REPLACE VIEW read_model.graph_relation AS
        SELECT e.*, read_model.public_graph_relationship_type(e) AS public_type,
               EXISTS (SELECT FROM read_model.consolidated_graph_position pair
                       WHERE pair.supporting_edge_id = e.edge_id) AS corroborates
        FROM read_model.graph_edge e
        WHERE read_model.ordinary_graph_edge_is_public(e)
          AND NOT EXISTS (
              SELECT FROM read_model.secondary_document_position s
              WHERE e.fact_kind = 'position' AND s.observation_id = e.observation_id OFFSET 0)
          AND CASE WHEN e.relationship_type = 'MANAGES' AND EXISTS (
                  SELECT FROM knowledge.corporate_mandate_organization binding
                  WHERE binding.position_observation_id = e.observation_id)
              THEN NOT EXISTS (
                  SELECT FROM read_model.corporate_mandate_graph_proof mandate
                  WHERE mandate.edge_id = e.edge_id AND mandate.claim_observation_id = e.observation_id)
              ELSE true END;
    END IF;
END;
$graph$;
