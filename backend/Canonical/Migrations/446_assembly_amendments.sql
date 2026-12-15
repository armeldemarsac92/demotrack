-- Existing V2 installations already have the annual tables and the stable keys.
DO $schema$
BEGIN
    IF to_regclass('ingestion.parliament_amendment_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check
            CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment'));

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
        provider_rank integer,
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
        removed boolean NOT NULL DEFAULT false,
        PRIMARY KEY (source, amendment_key),
        UNIQUE (observation_id),
        FOREIGN KEY (batch_id, observation_id) REFERENCES ingestion.parliament_amendment_observation (batch_id, observation_id)
    );

    CREATE TABLE ingestion.parliament_amendment_provider_key (
        source text NOT NULL REFERENCES ingestion.source (key),
        provider_id text NOT NULL CHECK (provider_id <> ''),
        amendment_key text NOT NULL CHECK (amendment_key <> ''),
        PRIMARY KEY (source, provider_id)
    );

    CREATE INDEX parliament_amendment_provider_stable_idx
        ON ingestion.parliament_amendment_provider_key (source, amendment_key, provider_id);

    CREATE INDEX parliament_amendment_latest_batch_idx
        ON ingestion.parliament_amendment_latest (source, batch_id);
END
$schema$;

-- Resolve the same official registry withdrawals for votes and signatures once per query.
CREATE VIEW read_model.parliament_retired_actor AS
WITH officials AS (
    SELECT * FROM (VALUES
        ('assemblee-votes', 'assemblee:person:', ARRAY['assemblee', 'assemblee-archives']),
        ('senat-votes', 'senat:person:', ARRAY['senat']),
        ('assemblee-amendments', 'assemblee:person:', ARRAY['assemblee', 'assemblee-archives']),
        ('senat-amendments', 'senat:person:', ARRAY['senat'])
    ) AS provider(source, prefix, registers)
), discarded AS MATERIALIZED (
    SELECT provider.source, provider.registers, b.id
    FROM officials AS provider
    JOIN ingestion.withdrawn_document AS discarded ON discarded.source = ANY(provider.registers)
    JOIN ingestion.batch AS b ON b.document_id = discarded.id
), removed AS MATERIALIZED (
    SELECT provider.source,
           CASE WHEN starts_with(w.external_id, prefix) THEN w.external_id ELSE prefix || w.external_id END AS actor_key
    FROM officials AS provider
    JOIN ingestion.withdrawal AS w ON w.source = ANY(array_append(provider.registers, provider.source))
    WHERE w.scope = 'observation' AND (starts_with(w.external_id, prefix)
        OR (prefix = 'assemblee:person:' AND w.external_id ~ '^PA[0-9]+$')
        OR (prefix = 'senat:person:' AND w.external_id ~ '^[A-Za-z0-9]{6}$'))
    UNION
    SELECT provider.source, person.source_entity_id
    FROM discarded AS provider
    CROSS JOIN LATERAL (
        SELECT source_entity_id, observation_id FROM ingestion.person_observation WHERE batch_id = provider.id OFFSET 0
    ) AS person
    JOIN ingestion.observation AS proof ON proof.id = person.observation_id
    WHERE proof.visibility = 'public' AND proof.assertion_kind = 'official_record' AND NOT EXISTS (
        SELECT FROM knowledge.identity AS registered
        CROSS JOIN LATERAL (
            SELECT FROM read_model.identity WHERE entity_id = registered.id LIMIT 1
        ) AS visible
        WHERE registered.source = ANY(provider.registers) AND registered.kind = 'person'
          AND registered.source_entity_id = person.source_entity_id
    )
)
SELECT * FROM removed;

CREATE OR REPLACE VIEW read_model.parliament_vote AS
SELECT vote.*
FROM ingestion.parliament_vote_observation AS vote
CROSS JOIN LATERAL (
    SELECT source, external_id FROM read_model.parliament_ballot
    WHERE observation_id = vote.ballot_id AND batch_id = vote.batch_id LIMIT 1
) AS ballot
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS w WHERE w.source = ballot.source AND w.scope = 'observation'
      AND w.external_id IN (vote.external_id,
          ballot.source || ':attribution:' || ballot.external_id || ':' || split_part(vote.actor_key, ':', 3))
)
AND NOT EXISTS (
    SELECT FROM read_model.parliament_retired_actor AS retired
    WHERE retired.source = ballot.source AND retired.actor_key IN (vote.actor_key, vote.delegator_key)
);

CREATE OR REPLACE VIEW read_model.parliament_amendment AS
SELECT amendment.observation_id, batch.id AS batch_id, batch.source, batch.revision, batch.publication_scope,
       evidence.external_id, amendment.provider_id, amendment.text_key, amendment.amendment_number,
       amendment.filed_on, amendment.result,
       -- An archive link or a split budget number does not identify a reliable HTML page.
       CASE WHEN batch.source = 'assemblee-amendments'
                  AND (amendment.record_url = d.url OR amendment.amendment_number ~ '^I{1,2}-')
                  AND amendment.provider_id ~ '^AMANR5L17[A-Za-z0-9]+$'
           THEN 'https://www.assemblee-nationale.fr/dyn/opendata/' || amendment.provider_id || '.json'
           ELSE amendment.record_url END AS record_url,
       evidence.locator, batch.document_id,
       legacy.id AS legacy_id, legacy.stable_id
FROM ingestion.parliament_amendment_observation AS amendment
JOIN ingestion.parliament_amendment_latest AS latest ON latest.observation_id = amendment.observation_id
    AND NOT latest.removed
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
JOIN ingestion.document AS d ON d.id = batch.document_id
CROSS JOIN LATERAL (
    SELECT batch.source || ':' || encode(sha256(convert_to(
               batch.source || ':' || d.sha256 || chr(10) || evidence.external_id, 'UTF8')), 'hex') AS id,
           batch.source || ':amendment:' || encode(sha256(convert_to(evidence.external_id, 'UTF8')), 'hex') AS stable_id
) AS legacy
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id IN (evidence.external_id, amendment.provider_id)
)
AND NOT EXISTS (
    -- The historical profile exposed both a stable ID and a version within an archive.
    SELECT FROM ingestion.withdrawal AS w
    WHERE w.source = batch.source AND batch.source = 'assemblee-amendments'
      AND w.external_id IN (legacy.id, legacy.stable_id)
)
AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    JOIN ingestion.parliament_amendment_provider_key AS alias
        ON alias.source = withdrawal.source AND alias.provider_id = withdrawal.external_id
    WHERE batch.source = 'senat-amendments' AND withdrawal.source = batch.source
      AND alias.amendment_key = latest.amendment_key
);

CREATE OR REPLACE VIEW read_model.parliament_amendment_author AS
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
AND NOT EXISTS (
    SELECT FROM read_model.parliament_retired_actor AS retired
    WHERE (retired.source, retired.actor_key) = (amendment.source, author.actor_key)
);

DO $schema$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE OR REPLACE FUNCTION read_model.source_document_scoped_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
            SELECT kind = 'amendment' AND EXISTS (SELECT FROM read_model.parliament_amendment WHERE observation_id = proof_id)
        $proof$;
    END IF;
END
$schema$;
