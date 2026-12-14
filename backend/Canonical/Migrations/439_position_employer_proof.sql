-- Keep existing links to the holder and the supporting mandate on both schemas.
ALTER TABLE knowledge.position
    ADD COLUMN IF NOT EXISTS employer_person_id uuid REFERENCES knowledge.identity (id),
    ADD COLUMN IF NOT EXISTS employer_position_observation_id bigint REFERENCES ingestion.position_observation (observation_id);

ALTER TABLE read_model.projected_position
    ADD COLUMN IF NOT EXISTS employer_person_id uuid REFERENCES knowledge.identity (id),
    ADD COLUMN IF NOT EXISTS employer_position_observation_id bigint REFERENCES ingestion.position_observation (observation_id);
