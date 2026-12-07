-- Withdrawal can acquire a foreign-key lock without waiting for a vote import.
INSERT INTO ingestion.source (key) VALUES ('assemblee-votes'), ('senat-votes')
ON CONFLICT DO NOTHING;

-- A withdrawal of the export continues to cover its later editions.
INSERT INTO ingestion.withdrawal (source, scope, external_id, recorded_at)
SELECT withdrawal.source, withdrawal.scope, 'archive:' || withdrawal.source, min(withdrawal.recorded_at)
FROM ingestion.withdrawal AS withdrawal
JOIN ingestion.document AS document ON document.source = withdrawal.source AND document.external_id = withdrawal.external_id
WHERE withdrawal.scope = 'document' AND withdrawal.source IN ('assemblee-votes', 'senat-votes')
GROUP BY withdrawal.source, withdrawal.scope
ON CONFLICT DO NOTHING;

UPDATE ingestion.document
SET external_id = 'archive:' || source,
    version = version || ':' || coalesce(to_char(provider_updated_at AT TIME ZONE 'UTC',
              'YYYY-MM-DD"T"HH24:MI:SS"Z"'), 'undated')
WHERE source IN ('assemblee-votes', 'senat-votes');

CREATE OR REPLACE VIEW read_model.parliament_ballot AS
SELECT observation.id AS observation_id, batch.id AS batch_id, batch.source, observation.external_id,
       ballot.ballot_number, ballot.title, ballot.held_on, ballot.result,
       observation.locator, batch.document_id
FROM ingestion.parliament_ballot_observation AS ballot
JOIN ingestion.public_observation AS observation ON observation.id = ballot.observation_id
JOIN ingestion.batch AS batch ON batch.id = ballot.batch_id
JOIN ingestion.source AS accepted ON accepted.key = batch.source AND accepted.revision = batch.revision
JOIN knowledge.source_projection AS active ON active.source = batch.source AND active.revision = batch.revision
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id = observation.external_id
);

ALTER TABLE ingestion.position_observation ADD COLUMN source_published_on date;

UPDATE ingestion.position_observation AS position
SET source_published_on = observation.observed_on
FROM ingestion.observation AS observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE position.observation_id = observation.id AND position.position_kind = 'parliamentary_mandate'
  AND batch.source IN ('assemblee', 'assemblee-archives');

UPDATE ingestion.observation AS observation
SET observed_on = (document.provider_updated_at AT TIME ZONE 'UTC')::date
FROM ingestion.position_observation AS position
JOIN ingestion.batch AS batch ON batch.id = position.batch_id
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE position.observation_id = observation.id AND position.position_kind = 'parliamentary_mandate'
  AND batch.source IN ('assemblee', 'assemblee-archives');
