ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract', 'amendment', 'lobbying_exercise', 'lobbying_activity', 'lobbying_client'));

CREATE TABLE ingestion.lobbying_exercise_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('lobbying_exercise') STORED,
    batch_id uuid NOT NULL,
    organization_key text NOT NULL,
    exercise_id bigint NOT NULL CHECK (exercise_id > 0),
    starts_on date NOT NULL,
    ends_on date NOT NULL CHECK (ends_on >= starts_on),
    published_at timestamp,
    publication_value text,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    FOREIGN KEY (batch_id, organization_key) REFERENCES ingestion.organization_observation (batch_id, source_entity_id),
    UNIQUE (batch_id, organization_key, exercise_id)
);

CREATE TABLE ingestion.lobbying_activity_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('lobbying_activity') STORED,
    batch_id uuid NOT NULL,
    organization_key text NOT NULL,
    exercise_id bigint NOT NULL,
    activity_id text NOT NULL CHECK (activity_id <> ''),
    subject text NOT NULL CHECK (subject <> ''),
    domains text[] NOT NULL,
    published_at timestamp,
    publication_value text,
    search_text text NOT NULL,
    search_vector tsvector GENERATED ALWAYS AS (to_tsvector('pg_catalog.simple'::regconfig, search_text)) STORED,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    FOREIGN KEY (batch_id, organization_key, exercise_id)
        REFERENCES ingestion.lobbying_exercise_observation (batch_id, organization_key, exercise_id),
    UNIQUE (batch_id, organization_key, activity_id)
);

CREATE INDEX lobbying_activity_search_idx ON ingestion.lobbying_activity_observation USING gin (search_vector);
CREATE INDEX lobbying_activity_organization_idx
    ON ingestion.lobbying_activity_observation (batch_id, organization_key, observation_id);

-- This is a declared client mention in the registration, with its provider
-- identifier and former-client flag. It has no reference to a client identity or an activity.
CREATE TABLE ingestion.lobbying_client_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('lobbying_client') STORED,
    batch_id uuid NOT NULL,
    organization_key text NOT NULL,
    identifier_type text NOT NULL CHECK (identifier_type <> ''),
    identifier text NOT NULL CHECK (identifier <> ''),
    client_name text NOT NULL CHECK (client_name <> ''),
    is_former boolean,
    search_text text NOT NULL,
    search_vector tsvector GENERATED ALWAYS AS (to_tsvector('pg_catalog.simple'::regconfig, search_text)) STORED,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    FOREIGN KEY (batch_id, organization_key) REFERENCES ingestion.organization_observation (batch_id, source_entity_id),
    UNIQUE (batch_id, organization_key, identifier_type, identifier)
);

CREATE INDEX lobbying_client_search_idx ON ingestion.lobbying_client_observation USING gin (search_vector);
CREATE INDEX lobbying_client_organization_idx
    ON ingestion.lobbying_client_observation (batch_id, organization_key, observation_id);

CREATE VIEW read_model.lobbying_registrant AS
SELECT identity.entity_id AS organization_id, identity.source_entity_id AS organization_key,
       batch.id AS batch_id, batch.source, batch.revision, batch.document_id
FROM ingestion.source AS accepted
JOIN knowledge.source_projection AS published
    ON (published.source, published.revision) = (accepted.key, accepted.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
JOIN read_model.projected_identity AS identity
    ON (identity.source, identity.revision, identity.document_id) = (batch.source, batch.revision, batch.document_id)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = identity.observation_id AND batch_id = batch.id LIMIT 1
) AS visible
WHERE accepted.key = 'lobbying' AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND identity.kind = 'organization';

CREATE VIEW read_model.lobbying_exercise AS
SELECT registrant.organization_id, registrant.source, registrant.revision, registrant.document_id,
       detail.observation_id, detail.batch_id, detail.organization_key,
       detail.exercise_id, detail.starts_on, detail.ends_on, detail.published_at, detail.publication_value,
       proof.external_id, proof.locator, proof.assertion_kind, proof.observed_on
FROM ingestion.lobbying_exercise_observation AS detail
JOIN read_model.lobbying_registrant AS registrant
    ON (registrant.batch_id, registrant.organization_key) = (detail.batch_id, detail.organization_key)
CROSS JOIN LATERAL (
    SELECT external_id, locator, assertion_kind, observed_on
    FROM ingestion.public_observation
    WHERE id = detail.observation_id AND batch_id = detail.batch_id
    LIMIT 1
) AS proof;

CREATE VIEW read_model.lobbying_activity AS
SELECT exercise.organization_id, exercise.source, exercise.revision, exercise.document_id,
       detail.observation_id, detail.batch_id, detail.organization_key, exercise.observation_id AS exercise_observation_id,
       detail.exercise_id, detail.activity_id, detail.subject, detail.domains, detail.published_at,
       detail.publication_value, proof.external_id, proof.locator, proof.assertion_kind, proof.observed_on,
       detail.search_vector
FROM ingestion.lobbying_activity_observation AS detail
JOIN read_model.lobbying_exercise AS exercise
    ON (exercise.batch_id, exercise.organization_key, exercise.exercise_id)
        = (detail.batch_id, detail.organization_key, detail.exercise_id)
CROSS JOIN LATERAL (
    SELECT external_id, locator, assertion_kind, observed_on
    FROM ingestion.public_observation
    WHERE id = detail.observation_id AND batch_id = detail.batch_id
    LIMIT 1
) AS proof;

CREATE VIEW read_model.lobbying_client AS
SELECT registrant.organization_id, registrant.source, registrant.revision, registrant.document_id,
       detail.observation_id, detail.batch_id, detail.organization_key, detail.identifier_type, detail.identifier,
       detail.client_name, detail.is_former, proof.external_id, proof.locator, proof.assertion_kind, proof.observed_on,
       detail.search_vector
FROM ingestion.lobbying_client_observation AS detail
JOIN read_model.lobbying_registrant AS registrant
    ON (registrant.batch_id, registrant.organization_key) = (detail.batch_id, detail.organization_key)
CROSS JOIN LATERAL (
    SELECT external_id, locator, assertion_kind, observed_on
    FROM ingestion.public_observation
    WHERE id = detail.observation_id AND batch_id = detail.batch_id
    LIMIT 1
) AS proof;

CREATE FUNCTION read_model.search_lobbying(mode text, terms text, after_id uuid, page_size int)
RETURNS TABLE (organization_id uuid, observation_id bigint, label text)
LANGUAGE plpgsql STABLE ROWS 101 AS $$
DECLARE
    query tsquery;
    bounded_size int := least(greatest(coalesce(page_size, 25), 0), 1001);
BEGIN
    IF terms IS NOT NULL AND btrim(terms) <> '' THEN
        IF char_length(terms) > 1024 OR terms !~ '^[[:alnum:]]+(:[*])?( *& *[[:alnum:]]+(:[*])?)*$' THEN
            RETURN;
        END IF;
        query := to_tsquery('pg_catalog.simple'::regconfig, terms);
    END IF;

    IF mode = 'lobbying-topic' THEN
        RETURN QUERY
        SELECT DISTINCT ON (activity.organization_id) activity.organization_id, activity.observation_id, activity.subject
        FROM read_model.lobbying_activity AS activity
        WHERE (after_id IS NULL OR activity.organization_id > after_id)
          AND (query IS NULL OR activity.search_vector @@ query)
        ORDER BY activity.organization_id, activity.observation_id
        LIMIT bounded_size;
    ELSIF mode = 'lobbying-client' THEN
        RETURN QUERY
        SELECT DISTINCT ON (client.organization_id) client.organization_id, client.observation_id, client.client_name
        FROM read_model.lobbying_client AS client
        WHERE (after_id IS NULL OR client.organization_id > after_id)
          AND (query IS NULL OR client.search_vector @@ query)
        ORDER BY client.organization_id, client.observation_id
        LIMIT bounded_size;
    END IF;
END;
$$;
