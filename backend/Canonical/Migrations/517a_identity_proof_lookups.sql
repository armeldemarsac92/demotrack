-- Citations and mandate summaries require a single independent anchor
-- when the actual witness is an alias. Plan that lookup only when needed.
CREATE FUNCTION read_model.independent_member_supported(witness uuid, representative uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT EXISTS (SELECT FROM read_model.independent_person_anchor
                   WHERE (canonical_id, alias_id) = (representative, witness))
       AND NOT EXISTS (SELECT FROM read_model.independent_person_anchor
                       WHERE (alias_id = witness AND canonical_id <> representative) OR canonical_id = witness)
$$;

CREATE OR REPLACE FUNCTION read_model.mandate_summary_endpoint_supported(witness uuid, representative uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT read_model.independent_member_supported(witness, representative)
       AND NOT EXISTS (SELECT FROM read_model.independent_person_anchor WHERE alias_id = representative)
$$;

CREATE OR REPLACE FUNCTION read_model.named_citation_supported(c knowledge.identity_candidate)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    WITH holders AS MATERIALIZED (
        SELECT h AS piece, endpoint.witness, endpoint.representative
        FROM (VALUES (c.claim_observation_id, c.claimant_id), (c.decision_observation_id, c.subject_id))
            endpoint(witness, representative)
        JOIN ingestion.named_act a ON a.observation_id = endpoint.witness
        JOIN knowledge.named_act_holder h ON (h.act_id, h.role) = (a.act_id, a.role)
    )
    SELECT EXISTS (
        SELECT FROM holders earlier, holders later
        WHERE (earlier.piece).observation_id = earlier.witness AND (later.piece).observation_id = later.witness
          AND (earlier.piece).act_id = c.reference_id AND knowledge.cites_named_act(earlier.piece, later.piece)
    )
    AND NOT EXISTS (
        SELECT FROM holders holder
        WHERE (holder.piece).entity_id <> holder.representative
          AND NOT read_model.independent_member_supported((holder.piece).entity_id, holder.representative)
    );
$$;

DO $$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN;
    END IF;

    -- The evidence view has already checked the complete attested
    -- employment proof. Reuse that result only when no other proof for
    -- the pair could influence the companion or appointment checks.
    CREATE OR REPLACE VIEW read_model.visible_lobbying_identity_link AS
    SELECT proof.*
    FROM read_model.lobbying_documented_identity_link_evidence proof
    WHERE CASE
        WHEN proof.method <> 'lobbying_documented_cabinet' THEN
            NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id)
        WHEN (
            SELECT count(*) = 1 AND bool_and(knowledge.is_lobbying_attested_employment(
                (evidence.proof).publisher_position_observation_id))
            FROM knowledge.lobbying_confirmed_decision_evidence evidence
            WHERE (evidence.canonical_id, evidence.alias_id) = (proof.canonical_id, proof.alias_id)
        ) THEN NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id)
        ELSE read_model.has_complete_cabinet_identity_proof(proof.canonical_id, proof.alias_id)
    END;
END;
$$;
