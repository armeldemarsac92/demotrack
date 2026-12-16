ALTER TABLE ingestion.document ADD COLUMN withdrawal_aliases text[] NOT NULL DEFAULT '{}';

-- Freeze the archive identifiers known at the time of each historical import.
-- New editions supply these identifiers before the first admission check.
WITH archives AS (
    SELECT id, split_part(ingestion.legacy_public_document_key(source, external_id, version, sha256),
                          ':rules:', 1) AS key, split_part(version, ':', 2) AS revision
    FROM ingestion.document
    WHERE source = 'jorf' AND split_part(version, ':', 3) IN ('stock', 'daily', 'daily-removals')
)
UPDATE ingestion.document d SET withdrawal_aliases = ARRAY[a.key, a.key || ':rules:' || a.revision]
FROM archives a WHERE d.id = a.id;

-- An older importer can finish an in-flight download during an upgrade.
-- It may not store a legacy archive without its withdrawal identifiers.
ALTER TABLE ingestion.document ADD CONSTRAINT jorf_archive_aliases CHECK (
    source <> 'jorf' OR split_part(version, ':', 3) NOT IN ('stock', 'daily', 'daily-removals')
    OR cardinality(withdrawal_aliases) > 0
);

CREATE OR REPLACE FUNCTION ingestion.edition_keys(producer text, ref text, version text, digest text, url text)
RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT ingestion.document_withdrawal_keys(producer, ref, version, digest)
        || ARRAY[nullif(url, ''), legacy, original, original || ':mandates-v3', original || ':mandates-v4']
    FROM (SELECT ingestion.legacy_public_document_key(producer, ref, version, digest) AS legacy) AS supplied
    CROSS JOIN LATERAL (SELECT substring(legacy FROM '^(.+):mandates-v5$') AS original) AS historical;
$$;

CREATE OR REPLACE VIEW ingestion.withdrawn_document AS
SELECT d.id, d.source, w.external_id AS withdrawal_key
FROM ingestion.document d
JOIN ingestion.withdrawal w ON w.source = d.source AND w.scope = 'document'
  AND w.external_id = ANY(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)
                          || d.withdrawal_aliases);

-- Use the same withdrawn documents for both direct and supporting evidence.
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
        ), documents AS (
            SELECT id FROM ingestion.withdrawn_document
            WHERE removed.scope = 'document' AND source = removed.source AND withdrawal_key = removed.external_id
        ), keys AS (
            SELECT current.id, removed.scope AS scope, removed.external_id AS key FROM current
            WHERE include_direct AND removed.scope = 'observation'
            UNION
            SELECT current.id, 'document', document.external_id
            FROM current JOIN ingestion.batch AS batch ON batch.id = current.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            JOIN documents ON documents.id = document.id
            WHERE include_direct OR document.external_id <> removed.external_id
            UNION
            SELECT current.id, CASE WHEN current.archive IS NULL THEN 'observation' ELSE 'document' END,
                   coalesce(current.archive, proof.external_id)
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM documents
                JOIN ingestion.observation_document AS linked ON linked.document_id = documents.id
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
