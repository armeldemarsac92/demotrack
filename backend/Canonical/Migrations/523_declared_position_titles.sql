ALTER TABLE ingestion.position_observation
    ADD COLUMN title_is_placeholder boolean NOT NULL DEFAULT false;

-- Historical HATVP activity rows did not record whether the adapter supplied
-- the generic title. Conservatively exclude these exact fallback labels from
-- title-based matching. New observations carry the distinction from the input.
UPDATE ingestion.position_observation AS position
SET title_is_placeholder = true
FROM ingestion.observation AS observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.id = position.observation_id
  AND batch.source = 'hatvp' AND observation.assertion_kind = 'declaration'
  AND starts_with(observation.external_id, 'hatvp:position:')
  AND (position.position_kind, position.title) IN (
      ('professional', 'Activité professionnelle déclarée'),
      ('consulting', 'Activité de conseil déclarée'),
      ('management', 'Fonction dirigeante déclarée'));
