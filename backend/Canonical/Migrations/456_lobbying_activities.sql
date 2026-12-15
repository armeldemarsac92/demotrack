-- Preserve all parts of one HATVP edition, including its client and staff evidence.
-- Older installations already hold the original tables, views and search vectors.
ALTER TABLE ingestion.organization_observation
    ADD COLUMN lobbying_sectors text[],
    ADD COLUMN lobbying_categories text[],
    ADD COLUMN lobbying_locators text[];

DO $schema$
BEGIN
    IF to_regclass('ingestion.lobbying_activity_observation') IS NULL THEN
        ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
            ADD CONSTRAINT observation_kind_check CHECK (kind IN
                ('person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment',
                 'declaration', 'interest', 'lobbying_exercise', 'lobbying_activity', 'lobbying_client'));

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
            expense_band_euro text,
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

        CREATE TABLE ingestion.lobbying_action_detail (
            activity_observation_id bigint NOT NULL REFERENCES ingestion.lobbying_activity_observation (observation_id),
            ordinal bigint NOT NULL CHECK (ordinal > 0),
            locator text NOT NULL CHECK (locator <> ''),
            types text[] NOT NULL,
            decision_types text[] NOT NULL,
            public_official_categories text[] NOT NULL,
            PRIMARY KEY (activity_observation_id, ordinal)
        );
    END IF;
END
$schema$;

ALTER TABLE ingestion.lobbying_action_detail ADD COLUMN beneficiaries text[] NOT NULL DEFAULT '{}';

CREATE OR REPLACE VIEW read_model.lobbying_registrant AS
SELECT identity.entity_id AS organization_id, identity.source_entity_id AS organization_key,
       batch.id AS batch_id, batch.source, batch.revision, batch.document_id
FROM knowledge.source_projection AS published
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
JOIN read_model.projected_identity AS identity
    ON (identity.source, identity.revision, identity.document_id) = (batch.source, batch.revision, batch.document_id)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = identity.observation_id AND batch_id = batch.id LIMIT 1
) AS visible
WHERE published.source = 'lobbying' AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND identity.kind = 'organization'
  AND NOT EXISTS (SELECT FROM knowledge.superseded_edition stale
                  WHERE (stale.source, stale.revision) = (published.source, published.revision));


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

CREATE OR REPLACE VIEW read_model.lobbying_activity AS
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

CREATE OR REPLACE VIEW read_model.lobbying_client AS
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

DO $schema$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE OR REPLACE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
            SELECT CASE kind
                WHEN 'ballot' THEN EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
                WHEN 'declaration' THEN EXISTS (SELECT FROM read_model.declaration WHERE observation_id = proof_id)
                WHEN 'interest' THEN EXISTS (SELECT FROM read_model.interest WHERE observation_id = proof_id)
                WHEN 'lobbying_exercise' THEN EXISTS (SELECT FROM read_model.lobbying_exercise WHERE observation_id = proof_id)
                WHEN 'lobbying_activity' THEN EXISTS (SELECT FROM read_model.lobbying_activity WHERE observation_id = proof_id)
                ELSE false END
        $proof$;
    END IF;
END
$schema$;

-- More than one publication can describe the same registrant.
CREATE OR REPLACE VIEW knowledge.employer_reference AS
SELECT name.request_key, reference.observation_id, reference.siren
FROM (
    SELECT knowledge.employer_key(display_name) AS request_key, observation_id, original_type, lobbying_categories
    FROM ingestion.organization_observation WHERE organization_kind = 'registered_interest_organization'
    UNION ALL
    SELECT knowledge.employer_key(usage_name), observation_id, original_type, lobbying_categories
    FROM ingestion.organization_observation
    WHERE organization_kind = 'registered_interest_organization' AND usage_name IS NOT NULL
) AS name
CROSS JOIN LATERAL (
    SELECT siren, observation_id FROM knowledge.organization_siren
    WHERE observation_id = name.observation_id AND purpose = 'identity' LIMIT 1
) AS reference
WHERE NOT EXISTS (
    SELECT FROM unnest(coalesce(name.lobbying_categories, ARRAY[name.original_type])) AS category
    WHERE lower(normalize(category)) IN ('travailleur indépendant', 'consultant indépendant', 'avocat indépendant')
)
UNION ALL
SELECT knowledge.employer_key(o.display_name), unit.observation_id, unit.siren
FROM ingestion.organization_observation AS o
CROSS JOIN LATERAL (
    SELECT siren, observation_id FROM read_model.verified_legal_unit_registration
    WHERE siren = substr(o.registry_identifiers[1], 7) AND observation_id = o.observation_id LIMIT 1
) AS unit
WHERE o.organization_kind = 'legal_unit';
