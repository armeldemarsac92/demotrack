-- The restored database already has the two typed tables and their keys.
DO $schema$
BEGIN
    IF to_regclass('ingestion.parliament_ballot_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot'));

    CREATE TABLE ingestion.parliament_ballot_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('ballot') STORED,
        batch_id uuid NOT NULL,
        ballot_number text NOT NULL CHECK (ballot_number <> ''),
        title text NOT NULL CHECK (title <> ''),
        held_on date,
        result text NOT NULL CHECK (result <> ''),
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
        FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
        UNIQUE (batch_id, observation_id)
    );

    CREATE TABLE ingestion.parliament_vote_observation (
        batch_id uuid NOT NULL,
        ballot_id bigint NOT NULL,
        actor_key text NOT NULL CHECK (actor_key <> ''),
        external_id text NOT NULL CHECK (external_id <> ''),
        position text NOT NULL CHECK (position <> ''),
        mandate_id text,
        by_delegation boolean,
        delegator_key text,
        source_status text,
        reason_code text,
        locator text NOT NULL CHECK (locator <> ''),
        PRIMARY KEY (batch_id, ballot_id, actor_key),
        FOREIGN KEY (batch_id, ballot_id) REFERENCES ingestion.parliament_ballot_observation (batch_id, observation_id)
    );
    CREATE INDEX parliament_vote_actor_idx
        ON ingestion.parliament_vote_observation (batch_id, actor_key, ballot_id);
END
$schema$;

CREATE OR REPLACE VIEW read_model.parliament_ballot AS
SELECT proof.id AS observation_id, batch.id AS batch_id, batch.source, proof.external_id,
       ballot.ballot_number, ballot.title, ballot.held_on, ballot.result, proof.locator, batch.document_id
FROM ingestion.parliament_ballot_observation AS ballot
JOIN ingestion.public_observation AS proof ON proof.id = ballot.observation_id
JOIN ingestion.batch AS batch ON batch.id = ballot.batch_id
JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (batch.source, batch.revision)
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS w WHERE w.source = batch.source
      AND ((w.scope = 'document' AND w.external_id = proof.external_id)
          OR w.external_id = batch.source || ':' || proof.external_id
          OR starts_with(w.external_id, batch.source || ':' || proof.external_id || ':'))
);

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
    SELECT FROM (
        -- Match withdrawals once per statement, even for an actor with thousands of votes.
        WITH officials AS (
            SELECT * FROM (VALUES
                ('assemblee-votes', 'assemblee:person:', ARRAY['assemblee', 'assemblee-archives']),
                ('senat-votes', 'senat:person:', ARRAY['senat'])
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
                OR (provider.source = 'assemblee-votes' AND w.external_id ~ '^PA[0-9]+$')
                OR (provider.source = 'senat-votes' AND w.external_id ~ '^[A-Za-z0-9]{6}$' AND EXISTS (
                    SELECT FROM ingestion.batch AS b
                    JOIN ingestion.person_observation AS actor ON actor.batch_id = b.id
                    JOIN ingestion.observation AS proof ON proof.id = actor.observation_id
                    WHERE b.source = ANY(provider.registers) AND actor.source_entity_id = prefix || w.external_id
                      AND proof.visibility = 'public' AND proof.assertion_kind = 'official_record'
                )))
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
        SELECT * FROM removed
    ) AS retired
    WHERE retired.source = ballot.source AND retired.actor_key IN (vote.actor_key, vote.delegator_key)
);

DO $schema$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE OR REPLACE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
            SELECT kind = 'ballot' AND EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
        $proof$;
    END IF;
END
$schema$;
