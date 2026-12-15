-- The restored schema has the original private editions and their withdrawal keys.
CREATE TABLE IF NOT EXISTS ingestion.senat_agas_edition (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    pages integer NOT NULL CHECK (pages > 0),
    alphabetical_url text NOT NULL,
    alphabetical_sha256 text NOT NULL CHECK (alphabetical_sha256 ~ '^[0-9a-f]{64}$'),
    directory_url text NOT NULL,
    directory_sha256 text NOT NULL CHECK (directory_sha256 ~ '^[0-9a-f]{64}$'),
    senate_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    senate_export_sha256 text NOT NULL CHECK (senate_export_sha256 ~ '^[0-9a-f]{64}$')
);

CREATE TABLE IF NOT EXISTS ingestion.senat_agas_candidate (
    occurrence_id text NOT NULL,
    batch_id uuid NOT NULL REFERENCES ingestion.senat_agas_edition (batch_id),
    withdrawal_key text NOT NULL,
    senator_matricule text NOT NULL CHECK (senator_matricule ~ '^[0-9]{5}[A-Z]$'),
    display_name text CHECK (display_name <> ''),
    pdf_locator text NOT NULL CHECK (pdf_locator <> ''),
    directory_locator text NOT NULL CHECK (directory_locator <> ''),
    actor_locator text NOT NULL CHECK (actor_locator <> ''),
    mandate_locator text NOT NULL CHECK (mandate_locator <> ''),
    actor_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    chamber_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    UNIQUE (batch_id, pdf_locator)
);

-- A restored complete list reuses its historical IDs in a new batch.
ALTER TABLE ingestion.senat_agas_candidate
    DROP CONSTRAINT IF EXISTS senat_agas_candidate_pkey,
    ADD PRIMARY KEY (occurrence_id, batch_id);

CREATE INDEX IF NOT EXISTS senat_agas_candidate_withdrawal_idx ON ingestion.senat_agas_candidate (withdrawal_key);
CREATE INDEX IF NOT EXISTS senat_agas_candidate_edition_idx ON ingestion.senat_agas_candidate (batch_id, senator_matricule, withdrawal_key);
CREATE INDEX IF NOT EXISTS senat_agas_candidate_named_idx ON ingestion.senat_agas_candidate (batch_id) WHERE display_name IS NOT NULL;

CREATE OR REPLACE VIEW ingestion.current_senat_agas_candidate AS
SELECT candidate.*, document.published_on AS edition
FROM ingestion.senat_agas_candidate AS candidate
JOIN ingestion.senat_agas_edition AS edition ON edition.batch_id = candidate.batch_id
JOIN ingestion.batch AS batch ON batch.id = candidate.batch_id AND batch.source = 'senat-agas'
JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN knowledge.source_projection AS reviewed ON (reviewed.source, reviewed.revision) = (batch.source, batch.revision)
JOIN ingestion.batch AS archived ON archived.id = edition.senate_batch_id AND archived.source = 'senat'
JOIN ingestion.document AS archived_export ON archived_export.id = archived.document_id
JOIN ingestion.source AS senate_active ON senate_active.key = archived.source
JOIN ingestion.batch AS senate ON (senate.source, senate.revision) = (senate_active.key, senate_active.revision)
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (senate.source, senate.revision)
JOIN ingestion.document AS senate_export ON senate_export.id = senate.document_id
WHERE candidate.display_name IS NOT NULL
  -- The original reference stays archived. Reuse it across mappings of the same official bytes.
  AND (senate.id = archived.id OR (
      archived_export.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
      AND senate_export.url = archived_export.url
      AND senate_export.sha256 = edition.senate_export_sha256
      AND archived_export.sha256 = edition.senate_export_sha256
      AND archived_export.version IN ('export_sens.sql', 'export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3', 'export_sens.sql:mandates-v4')
      AND senate_export.version IN ('export_sens.sql', 'export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3', 'export_sens.sql:mandates-v4')
  ))
  AND NOT EXISTS (
      SELECT FROM unnest(ARRAY[candidate.actor_observation_id, candidate.mandate_observation_id,
          candidate.chamber_observation_id]) AS reference(id)
      LEFT JOIN ingestion.observation AS stored ON (stored.id, stored.batch_id) = (reference.id, archived.id)
      WHERE NOT EXISTS (
          SELECT FROM ingestion.public_observation AS current
          WHERE (current.batch_id, current.external_id, current.kind, current.locator, current.assertion_kind)
              = (senate.id, stored.external_id, stored.kind, stored.locator, stored.assertion_kind)
      )
  )
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id IN (batch.document_id, senate.document_id))
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
        AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (candidate.occurrence_id, candidate.withdrawal_key)
  );

-- Enforce outstanding withdrawals in the same transaction, including a request
-- on an older spelling received after a corrected list was prepared.
CREATE FUNCTION ingestion.redact_senat_agas() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF TG_TABLE_NAME = 'withdrawal' THEN
        IF NEW.source = 'senat' THEN
            UPDATE ingestion.senat_agas_candidate AS candidate SET display_name = NULL
            WHERE display_name IS NOT NULL AND (
                (NEW.scope = 'observation' AND NEW.external_id = candidate.senator_matricule)
                OR EXISTS (
                    SELECT FROM unnest(ARRAY[candidate.actor_observation_id, candidate.mandate_observation_id,
                        candidate.chamber_observation_id]) AS reference(id)
                    WHERE NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = reference.id)
                )
            );
            RETURN NULL;
        END IF;
    END IF;

    -- For a stable key, freeze the latest known edition at withdrawal, or
    -- use its first occurrence if the request preceded collection.
    WITH requests AS MATERIALIZED (
        SELECT external_id, scope, recorded_at FROM ingestion.withdrawal
        WHERE source = 'senat-agas' AND scope = 'observation'
    ), targets AS MATERIALIZED (
        SELECT target.batch_id, target.senator_matricule, target.withdrawal_key
        FROM requests AS request
        CROSS JOIN LATERAL (
            SELECT candidate.batch_id, candidate.senator_matricule, candidate.withdrawal_key
            FROM ingestion.senat_agas_candidate AS candidate
            JOIN ingestion.batch AS edition ON edition.id = candidate.batch_id
            WHERE request.external_id IN (candidate.occurrence_id, candidate.withdrawal_key)
            ORDER BY (edition.accepted_at <= request.recorded_at) DESC,
                     CASE WHEN edition.accepted_at <= request.recorded_at THEN edition.revision END DESC,
                     edition.revision
            LIMIT 1
        ) AS target
    )
    UPDATE ingestion.senat_agas_candidate AS candidate SET display_name = NULL
    FROM ingestion.batch AS batch
    WHERE candidate.batch_id = batch.id AND candidate.display_name IS NOT NULL AND (
        EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
        OR EXISTS (
            SELECT FROM targets AS target
            WHERE target.senator_matricule = candidate.senator_matricule
              AND (target.withdrawal_key = candidate.withdrawal_key OR NOT EXISTS (
                SELECT FROM ingestion.senat_agas_candidate AS known
                WHERE known.batch_id = target.batch_id AND known.senator_matricule = target.senator_matricule
                  AND known.withdrawal_key = candidate.withdrawal_key
              ))
        )
    );
    RETURN NULL;
END;
$$;

CREATE TRIGGER redact_senat_agas_on_withdrawal
AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source IN ('senat-agas', 'senat'))
EXECUTE FUNCTION ingestion.redact_senat_agas();

CREATE TRIGGER redact_senat_agas_on_import
AFTER INSERT ON ingestion.senat_agas_candidate
FOR EACH STATEMENT EXECUTE FUNCTION ingestion.redact_senat_agas();
