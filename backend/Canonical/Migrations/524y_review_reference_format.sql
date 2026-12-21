-- A remapping may preserve the keys of earlier references. Keep the
-- original receipt, including its reader version, for every edition.
ALTER TABLE ingestion.batch ADD COLUMN reference_format text;

-- Backfill the formats already accepted by the internal roster reader.
UPDATE ingestion.batch batch SET reference_format = 'parliamentary-members-v1'
FROM ingestion.document document
WHERE batch.document_id = document.id AND batch.source = 'senat'
  AND document.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
  AND document.version IN ('export_sens.sql', 'export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3',
                           'export_sens.sql:mandates-v4', 'export_sens.sql:mandates-v5');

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
      archived.reference_format = senate.reference_format
      AND senate_export.url = archived_export.url
      AND senate_export.sha256 = edition.senate_export_sha256
      AND archived_export.sha256 = edition.senate_export_sha256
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
