CREATE INDEX relationship_observation_batch_idx ON ingestion.relationship_observation (batch_id);

INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
SELECT observation.id, 'document', batch.publication_scope
FROM ingestion.batch AS batch
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
WHERE batch.source = 'hatvp-mobility-opinions' AND batch.publication_scope <> ''
ON CONFLICT DO NOTHING;

CREATE TEMP TABLE mobility_position_successor ON COMMIT DROP AS
SELECT observation.id, observation.external_id AS previous_key,
       document.external_id || ':office:' || encode(sha256(convert_to(
           position.normalized_title || '|' ||
           coalesce(to_char(position.effective_from, 'YYYY-MM-DD') || ':' || position.effective_from_precision, '') || '|' ||
           coalesce(to_char(position.effective_to, 'YYYY-MM-DD') || ':' || position.effective_to_precision, ''),
           'UTF8')), 'hex') AS current_key
FROM ingestion.batch AS batch
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
JOIN ingestion.position_observation AS position ON position.observation_id = observation.id
WHERE batch.source = 'hatvp-mobility-opinions';

INSERT INTO ingestion.observation_withdrawal_key AS alias (observation_id, scope, external_id, carry_forward)
SELECT id, 'observation', current_key, true FROM mobility_position_successor
WHERE previous_key <> current_key
ON CONFLICT (observation_id, scope, external_id) DO UPDATE SET carry_forward = true;

INSERT INTO ingestion.withdrawal (source, scope, external_id)
SELECT withdrawal.source, withdrawal.scope, successor.current_key
FROM mobility_position_successor AS successor
JOIN ingestion.withdrawal AS withdrawal ON withdrawal.external_id = successor.previous_key
WHERE withdrawal.source = 'hatvp-mobility-opinions' AND withdrawal.scope = 'observation'
ON CONFLICT DO NOTHING;
