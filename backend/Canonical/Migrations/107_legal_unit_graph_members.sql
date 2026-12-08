-- Use the confirmed decision and its current public proofs in both directions.
-- Cache the same indexed proof plan across requested IDs on pooled connections.
-- The graph keeps the lobbying registrant's existing public identifier.
CREATE FUNCTION read_model.legal_unit_graph_registrant(unit_id uuid) RETURNS uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE decision.claimant_id = unit_id AND decision.method = 'exact_legal_unit_siren'
          AND decision.rule_version = 1 AND decision.state = 'confirmed'
    ) THEN
        RETURN NULL;
    END IF;

    RETURN (
        SELECT (array_agg(member.alias_id))[1]
        FROM (
            SELECT proof.alias_id
            FROM read_model.lobbying_legal_unit_identity_evidence AS proof
            WHERE proof.canonical_id = unit_id
            LIMIT 2
        ) AS member
        HAVING count(*) = 1
    );
END;
$$;

CREATE FUNCTION read_model.lobbying_graph_legal_unit(registrant_id uuid) RETURNS uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE decision.subject_id = registrant_id AND decision.method = 'exact_legal_unit_siren'
          AND decision.rule_version = 1 AND decision.state = 'confirmed'
    ) THEN
        RETURN NULL;
    END IF;

    RETURN (
        SELECT (array_agg(member.canonical_id))[1]
        FROM (
            SELECT proof.canonical_id
            FROM read_model.lobbying_legal_unit_identity_evidence AS proof
            WHERE proof.alias_id = registrant_id
            LIMIT 2
        ) AS member
        HAVING count(*) = 1
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
DECLARE
    registered record;
    requested record;
    anchor_id uuid;
BEGIN
    SELECT stored.kind, stored.source INTO registered FROM knowledge.identity AS stored WHERE stored.id = requested_id;
    IF NOT FOUND THEN
        RETURN;
    END IF;
    IF registered.kind <> 'organization' AND registered.source NOT IN ('documented-transitions', 'lobbying') THEN
        RETURN QUERY SELECT * FROM read_model.resolve_graph_node(requested_id);
        RETURN;
    END IF;

    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF registered.kind = 'organization' THEN
        anchor_id := read_model.documented_graph_organization_anchor(requested_id);
        IF anchor_id IS NULL AND registered.source = 'entreprises' THEN
            anchor_id := read_model.legal_unit_graph_registrant(requested_id);
        END IF;
    ELSE
        SELECT proof.canonical_id INTO anchor_id
        FROM read_model.lobbying_documented_identity_proof AS proof
        WHERE proof.alias_id = requested_id AND CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL
            THEN read_model.has_complete_cabinet_identity_proof(proof.canonical_id, proof.alias_id)
            ELSE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id) END;
    END IF;
    IF anchor_id IS NOT NULL THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor_id LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;
    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;
