-- On a restored database the original publication adapter serves directory
-- and parliamentary proofs. Reuse its plan for the same pair throughout the
-- profile, including when both the graph and the directory need to verify it.
DO $migration$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NULL THEN RETURN; END IF;

    CREATE FUNCTION read_model.official_position_affiliation_evidence_at(representative uuid, member uuid)
    RETURNS SETOF read_model.visible_identity_link
    LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $proof$
    BEGIN
        RETURN QUERY SELECT proof.* FROM read_model.official_position_affiliation_link_evidence proof
        WHERE (proof.canonical_id, proof.alias_id) = (representative, member);
    END;
    $proof$;
    UPDATE knowledge.identity_publication_proof_adapter
    SET pair_lookup = 'read_model.official_position_affiliation_evidence_at'::regproc
    WHERE method = 'official_position_affiliation'
      AND proof_view = 'read_model.official_position_affiliation_link_evidence'::regclass;

    -- The adapter also serves earlier non-hearing affiliations. The hearing
    -- reader selects its own typed mentions and retains its two extra vetoes.
    CREATE OR REPLACE FUNCTION read_model.official_affiliations_for_pair(representative uuid, member uuid)
    RETURNS SETOF read_model.official_hearing_affiliation_link_evidence
    LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $proof$
    BEGIN
        RETURN QUERY SELECT proof.* FROM read_model.official_position_affiliation_evidence_at(representative, member) proof
        WHERE EXISTS (SELECT FROM ingestion.official_hearing_affiliation_input mention
                      WHERE mention.observation_id = proof.decision_observation_id AND NOT mention.reference)
          AND read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id)
          AND NOT read_model.official_affiliation_competes(proof.canonical_id, proof.alias_id);
    END;
    $proof$;
END;
$migration$;
