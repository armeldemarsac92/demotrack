CREATE OR REPLACE FUNCTION read_model.resolve_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    requested record;
    anchors uuid[];
    proof_methods text[];
BEGIN
    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT array_agg(DISTINCT endpoint.method) INTO proof_methods
    FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.alias_id = requested_id;

    IF proof_methods IS NULL THEN
        RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
        RETURN;
    END IF;

    -- A provider-only alias needs only the public provider proof and its exclusion check.
    IF proof_methods = ARRAY['exact_provider_id'] THEN
        SELECT ARRAY (
            SELECT DISTINCT link.canonical_id
            FROM read_model.assemblee_identity_link_evidence AS link
            WHERE link.alias_id = requested_id
              AND NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
            LIMIT 2
        ) INTO anchors;
    ELSE
        SELECT ARRAY (
            SELECT DISTINCT link.canonical_id
            FROM read_model.identity_link AS link
            WHERE link.alias_id = requested_id
            LIMIT 2
        ) INTO anchors;
    END IF;

    IF cardinality(anchors) = 1 THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchors[1] LIMIT 1;

        IF FOUND THEN
            RETURN;
        END IF;
    END IF;

    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;
