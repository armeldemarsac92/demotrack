CREATE OR REPLACE VIEW ingestion.current_senat_agas_candidate AS
SELECT candidate.*, document.published_on AS edition
FROM ingestion.senat_agas_candidate AS candidate
JOIN ingestion.senat_agas_edition AS edition ON edition.batch_id = candidate.batch_id
JOIN ingestion.batch AS batch ON batch.id = candidate.batch_id AND batch.source = 'senat-agas'
JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.batch AS senate ON senate.id = edition.senate_batch_id AND senate.source = 'senat'
JOIN ingestion.source AS senate_active ON (senate_active.key, senate_active.revision) = (senate.source, senate.revision)
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (senate.source, senate.revision)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = candidate.actor_observation_id LIMIT 1
) AS actor_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = candidate.mandate_observation_id LIMIT 1
) AS mandate_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = candidate.chamber_observation_id LIMIT 1
) AS chamber_proof
WHERE candidate.display_name IS NOT NULL
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
        AND ((withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id)
          OR (withdrawal.scope = 'observation' AND withdrawal.external_id IN (candidate.occurrence_id, candidate.withdrawal_key)))
  );
