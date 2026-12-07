ALTER TABLE ingestion.lobbying_exercise_observation ADD COLUMN expense_band_euro text;

CREATE TABLE ingestion.lobbying_action_detail (
    activity_observation_id bigint NOT NULL REFERENCES ingestion.lobbying_activity_observation (observation_id),
    ordinal bigint NOT NULL CHECK (ordinal > 0),
    locator text NOT NULL CHECK (locator <> ''),
    types text[] NOT NULL,
    decision_types text[] NOT NULL,
    public_official_categories text[] NOT NULL,
    PRIMARY KEY (activity_observation_id, ordinal)
);

CREATE OR REPLACE VIEW read_model.lobbying_exercise AS
SELECT registrant.organization_id, registrant.source, registrant.revision, registrant.document_id,
       detail.observation_id, detail.batch_id, detail.organization_key,
       detail.exercise_id, detail.starts_on, detail.ends_on, detail.published_at, detail.publication_value,
       proof.external_id, proof.locator, proof.assertion_kind, proof.observed_on, detail.expense_band_euro
FROM ingestion.lobbying_exercise_observation AS detail
JOIN read_model.lobbying_registrant AS registrant
    ON (registrant.batch_id, registrant.organization_key) = (detail.batch_id, detail.organization_key)
CROSS JOIN LATERAL (
    SELECT external_id, locator, assertion_kind, observed_on
    FROM ingestion.public_observation
    WHERE id = detail.observation_id AND batch_id = detail.batch_id
    LIMIT 1
) AS proof;
