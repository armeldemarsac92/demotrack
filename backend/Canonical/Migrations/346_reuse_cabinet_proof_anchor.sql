SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE OR REPLACE FUNCTION read_model.has_complete_cabinet_identity_proof(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    proof knowledge.lobbying_documented_identity_link;
BEGIN
    SELECT link.* INTO proof
    FROM read_model.lobbying_documented_identity_proof AS link
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias) AND link.cabinet_decision_observation_id IS NOT NULL;
    IF NOT FOUND OR read_model.identity_link_excluded(canonical, alias) THEN
        RETURN false;
    END IF;

    -- The proof view already checks the appointment anchor for this non-attested branch.
    IF knowledge.is_lobbying_attested_employment(proof.publisher_position_observation_id) THEN
        RETURN true;
    END IF;

    RETURN EXISTS (
        SELECT FROM knowledge.identity_evidence AS publisher
        WHERE (publisher.observation_id, publisher.entity_id) = (proof.publisher_person_observation_id, canonical)
    ) OR EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS companion
        JOIN knowledge.position AS registry ON registry.observation_id = companion.registry_position_observation_id
        WHERE companion.canonical_id = canonical AND companion.alias_id <> alias
          AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
          AND companion.registry_position_observation_id = proof.registry_position_observation_id
          AND registry.person_id IN (alias, companion.alias_id)
          AND NOT read_model.identity_link_excluded(companion.canonical_id, companion.alias_id)
    );
END;
$$;
