INSERT INTO ingestion.source (key) VALUES ('assemblee-amendments'), ('senat-amendments') ON CONFLICT DO NOTHING;

ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract', 'amendment'));

CREATE TABLE ingestion.parliament_amendment_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('amendment') STORED,
    batch_id uuid NOT NULL,
    provider_id text NOT NULL CHECK (provider_id <> ''),
    text_key text NOT NULL CHECK (text_key <> ''),
    amendment_number text NOT NULL CHECK (amendment_number <> ''),
    filed_on date NOT NULL,
    result text,
    record_url text NOT NULL CHECK (record_url <> ''),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    UNIQUE (batch_id, observation_id),
    UNIQUE (batch_id, provider_id)
);

CREATE INDEX parliament_amendment_text_idx
    ON ingestion.parliament_amendment_observation (batch_id, text_key, observation_id);
CREATE INDEX parliament_amendment_provider_idx
    ON ingestion.parliament_amendment_observation (provider_id, batch_id, observation_id);

CREATE TABLE ingestion.parliament_amendment_author (
    batch_id uuid NOT NULL,
    amendment_id bigint NOT NULL,
    actor_key text NOT NULL CHECK (actor_key ~ '^(assemblee:person:PA[0-9]+|senat:person:[A-Za-z0-9]{6})$'),
    external_id text NOT NULL CHECK (external_id <> ''),
    role text NOT NULL CHECK (role IN ('auteur', 'cosignataire')),
    locator text NOT NULL CHECK (locator <> ''),
    PRIMARY KEY (batch_id, amendment_id, actor_key),
    FOREIGN KEY (batch_id, amendment_id) REFERENCES ingestion.parliament_amendment_observation (batch_id, observation_id)
);

CREATE INDEX parliament_amendment_author_actor_idx
    ON ingestion.parliament_amendment_author (batch_id, actor_key, amendment_id);

-- A corrected Assembly filing date can move the same amendment to another annual scope.
-- Retain its last official location even when a later edition removes it from that scope.
CREATE TABLE ingestion.parliament_amendment_latest (
    source text NOT NULL REFERENCES ingestion.source (key),
    amendment_key text NOT NULL CHECK (amendment_key <> ''),
    edition_updated_at timestamptz NOT NULL,
    revision bigint NOT NULL CHECK (revision > 0),
    batch_id uuid NOT NULL,
    observation_id bigint NOT NULL,
    PRIMARY KEY (source, amendment_key),
    UNIQUE (observation_id),
    FOREIGN KEY (batch_id, observation_id) REFERENCES ingestion.parliament_amendment_observation (batch_id, observation_id)
);

CREATE VIEW read_model.parliament_amendment AS
SELECT amendment.observation_id, batch.id AS batch_id, batch.source, batch.revision, batch.publication_scope,
       evidence.external_id, amendment.provider_id, amendment.text_key, amendment.amendment_number,
       amendment.filed_on, amendment.result, amendment.record_url, evidence.locator, batch.document_id
FROM ingestion.parliament_amendment_observation AS amendment
JOIN ingestion.parliament_amendment_latest AS latest ON latest.observation_id = amendment.observation_id
JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision) = (amendment.batch_id, latest.source, latest.revision)
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
CROSS JOIN LATERAL (
    SELECT external_id, locator FROM ingestion.public_observation
    WHERE id = amendment.observation_id AND batch_id = batch.id
    LIMIT 1
) AS evidence
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id IN (evidence.external_id, amendment.provider_id)
)
AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    JOIN ingestion.parliament_amendment_observation AS former ON former.provider_id = withdrawal.external_id
    JOIN ingestion.batch AS edition ON edition.id = former.batch_id AND edition.source = batch.source
    JOIN ingestion.observation AS former_proof ON former_proof.id = former.observation_id
    WHERE batch.source = 'senat-amendments' AND withdrawal.source = batch.source
      AND former_proof.external_id = evidence.external_id
);

CREATE VIEW read_model.parliament_amendment_author AS
SELECT author.*
FROM ingestion.parliament_amendment_author AS author
CROSS JOIN LATERAL (
    SELECT source
    FROM read_model.parliament_amendment
    WHERE batch_id = author.batch_id AND observation_id = author.amendment_id
    LIMIT 1
) AS amendment
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = amendment.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = author.external_id
)
AND NOT ingestion.parliament_actor_withdrawn(amendment.source, author.actor_key);

CREATE OR REPLACE FUNCTION ingestion.parliament_actor_withdrawn(vote_source text, actor_key text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    actor_sources text[];
    actor_prefix text;
    key_pattern text;
    raw_key text;
BEGIN
    CASE
        WHEN vote_source IN ('assemblee-votes', 'assemblee-amendments') THEN
            actor_sources := ARRAY['assemblee', 'assemblee-archives'];
            actor_prefix := 'assemblee:person:';
            key_pattern := '^PA[0-9]+$';
        WHEN vote_source IN ('senat-votes', 'senat-amendments') THEN
            actor_sources := ARRAY['senat'];
            actor_prefix := 'senat:person:';
            key_pattern := '^[A-Za-z0-9]{6}$';
        ELSE RETURN false;
    END CASE;

    raw_key := substr(actor_key, length(actor_prefix) + 1);
    IF NOT starts_with(actor_key, actor_prefix) OR raw_key !~ key_pattern THEN
        RETURN false;
    END IF;

    IF EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = ANY(array_append(actor_sources, vote_source))
          AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (actor_key, raw_key)
          AND (withdrawal.external_id = actor_key OR vote_source IN ('assemblee-votes', 'assemblee-amendments') OR EXISTS (
              SELECT FROM ingestion.batch AS batch
              JOIN ingestion.person_observation AS person ON person.batch_id = batch.id AND person.source_entity_id = actor_key
              JOIN ingestion.observation AS observation ON observation.id = person.observation_id
              WHERE batch.source = ANY(actor_sources)
                AND observation.visibility = 'public' AND observation.assertion_kind = 'official_record'
          ))
    ) THEN
        RETURN true;
    END IF;

    -- Read person proofs only if an actor source has withdrawn a document.
    IF NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = ANY(actor_sources) AND withdrawal.scope = 'document'
    ) THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT
        FROM ingestion.batch AS batch
        JOIN ingestion.person_observation AS person ON person.batch_id = batch.id AND person.source_entity_id = actor_key
        JOIN ingestion.observation AS observation ON observation.id = person.observation_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
            AND withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id
        WHERE batch.source = ANY(actor_sources)
          AND observation.visibility = 'public' AND observation.assertion_kind = 'official_record'
    ) AND NOT EXISTS (
        SELECT
        FROM knowledge.identity AS registered
        CROSS JOIN LATERAL (
            SELECT 1 FROM read_model.identity AS published WHERE published.entity_id = registered.id LIMIT 1
        ) AS visible
        WHERE registered.source = ANY(actor_sources) AND registered.kind = 'person' AND registered.source_entity_id = actor_key
    );
END;
$$;
