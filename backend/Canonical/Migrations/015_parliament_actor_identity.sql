CREATE TABLE knowledge.assemblee_identity_link (
    source_entity_id text PRIMARY KEY CHECK (source_entity_id ~ '^assemblee:person:PA[0-9]+$'),
    canonical_id uuid NOT NULL UNIQUE REFERENCES knowledge.identity (id),
    alias_id uuid NOT NULL UNIQUE REFERENCES knowledge.identity (id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    CHECK (canonical_id <> alias_id)
);

CREATE FUNCTION knowledge.refresh_assemblee_identity_links() RETURNS void
LANGUAGE sql AS $$
    WITH matches AS MATERIALIZED (
        SELECT current_actor.source_entity_id, current_actor.entity_id AS canonical_id, archive_actor.entity_id AS alias_id,
               current_proof.id AS canonical_observation_id, archive_proof.id AS alias_observation_id
        FROM read_model.projected_identity AS current_actor
        JOIN read_model.projected_identity AS archive_actor USING (source_entity_id, kind)
        JOIN ingestion.observation AS current_proof ON current_proof.id = current_actor.observation_id
        JOIN ingestion.observation AS archive_proof ON archive_proof.id = archive_actor.observation_id
        WHERE current_actor.source = 'assemblee' AND archive_actor.source = 'assemblee-archives'
          AND current_actor.kind = 'person' AND current_actor.source_entity_id ~ '^assemblee:person:PA[0-9]+$'
          AND current_proof.assertion_kind = 'official_record' AND archive_proof.assertion_kind = 'official_record'
          AND current_actor.source_entity_id = 'assemblee:person:' || current_proof.source_record_id
          AND archive_actor.source_entity_id = 'assemblee:person:' || archive_proof.source_record_id
    ), removed AS (
        DELETE FROM knowledge.assemblee_identity_link AS link
        WHERE NOT EXISTS (SELECT FROM matches WHERE matches.source_entity_id = link.source_entity_id)
    )
    INSERT INTO knowledge.assemblee_identity_link AS link (
        source_entity_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id)
    SELECT source_entity_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id FROM matches
    ON CONFLICT (source_entity_id) DO UPDATE
    SET canonical_observation_id = EXCLUDED.canonical_observation_id,
        alias_observation_id = EXCLUDED.alias_observation_id
    WHERE (link.canonical_observation_id, link.alias_observation_id)
        IS DISTINCT FROM (EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id);
$$;

-- Populate links for editions that were already projected before this migration.
SELECT knowledge.refresh_assemblee_identity_links();

ALTER VIEW read_model.identity_link RENAME TO nominal_identity_link;

CREATE VIEW read_model.identity_link AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link AS nominal
UNION ALL
SELECT link.canonical_id, link.alias_id, NULL::bigint, NULL::bigint, NULL::text, 1,
       'exact_provider_id', link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id
FROM knowledge.assemblee_identity_link AS link
JOIN ingestion.public_observation AS current_proof ON current_proof.id = link.canonical_observation_id
JOIN ingestion.public_observation AS archive_proof ON archive_proof.id = link.alias_observation_id;

CREATE FUNCTION ingestion.parliament_actor_withdrawn(vote_source text, actor_key text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    WITH actor AS (
        SELECT actor_sources, substr(actor_key, length(prefix) + 1) AS raw_key
        FROM (VALUES
            ('assemblee-votes', 'assemblee:person:', '^PA[0-9]+$', ARRAY['assemblee', 'assemblee-archives']),
            ('senat-votes', 'senat:person:', '^[A-Za-z0-9]{6}$', ARRAY['senat'])
        ) AS provider(source, prefix, key_pattern, actor_sources)
        WHERE provider.source = vote_source AND starts_with(actor_key, prefix)
          AND substr(actor_key, length(prefix) + 1) ~ key_pattern
    ), proofs AS NOT MATERIALIZED (
        SELECT batch.source, observation.id AS observation_id, document.external_id AS document_key
        FROM actor
        JOIN ingestion.batch AS batch ON batch.source = ANY(actor.actor_sources)
        JOIN ingestion.person_observation AS person ON person.batch_id = batch.id AND person.source_entity_id = actor_key
        JOIN ingestion.observation AS observation ON observation.id = person.observation_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE observation.visibility = 'public' AND observation.assertion_kind = 'official_record'
    )
    SELECT EXISTS (
        SELECT FROM actor
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = ANY(array_append(actor.actor_sources, vote_source))
            AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (actor_key, actor.raw_key)
        WHERE withdrawal.external_id = actor_key OR vote_source = 'assemblee-votes' OR EXISTS (SELECT FROM proofs)
    ) OR EXISTS (
        SELECT FROM actor
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = ANY(actor.actor_sources) AND withdrawal.scope = 'document'
        JOIN proofs ON proofs.source = withdrawal.source AND proofs.document_key = withdrawal.external_id
    ) AND NOT EXISTS (
        SELECT FROM proofs
        JOIN ingestion.public_observation AS public_proof ON public_proof.id = proofs.observation_id
    );
$$;

CREATE OR REPLACE VIEW read_model.parliament_vote AS
SELECT vote.*
FROM ingestion.parliament_vote_observation AS vote
CROSS JOIN LATERAL (
    SELECT source
    FROM read_model.parliament_ballot
    WHERE observation_id = vote.ballot_id AND batch_id = vote.batch_id
    LIMIT 1
) AS ballot
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ballot.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = vote.external_id
)
AND NOT ingestion.parliament_actor_withdrawn(ballot.source, vote.actor_key)
AND NOT coalesce(ingestion.parliament_actor_withdrawn(ballot.source, vote.delegator_key), false);
