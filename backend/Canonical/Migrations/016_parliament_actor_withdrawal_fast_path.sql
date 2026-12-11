CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link AS nominal
UNION ALL
SELECT link.canonical_id, link.alias_id, NULL::bigint, NULL::bigint, NULL::text, 1,
       'exact_provider_id', link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id
FROM knowledge.assemblee_identity_link AS link
JOIN LATERAL (
    SELECT source_record_id FROM ingestion.public_observation WHERE id = link.canonical_observation_id LIMIT 1
) AS current_proof ON true
JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = link.alias_observation_id LIMIT 1
) AS archive_proof ON true;

CREATE OR REPLACE FUNCTION ingestion.parliament_actor_withdrawn(vote_source text, actor_key text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    actor_sources text[];
    actor_prefix text;
    key_pattern text;
    raw_key text;
BEGIN
    CASE vote_source
        WHEN 'assemblee-votes' THEN
            actor_sources := ARRAY['assemblee', 'assemblee-archives'];
            actor_prefix := 'assemblee:person:';
            key_pattern := '^PA[0-9]+$';
        WHEN 'senat-votes' THEN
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
          AND (withdrawal.external_id = actor_key OR vote_source = 'assemblee-votes' OR EXISTS (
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
