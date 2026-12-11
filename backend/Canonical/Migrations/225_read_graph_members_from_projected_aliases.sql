CREATE OR REPLACE FUNCTION read_model.graph_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT ROWS 4 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN NEXT anchor_id;

    -- Only a projected alias of this anchor can resolve back to it. Resolve
    -- each candidate once to apply the current proof and competition checks.
    RETURN QUERY
    SELECT candidate.alias_id
    FROM (
        SELECT DISTINCT link.alias_id
        FROM knowledge.identity_publication_link AS link
        WHERE link.canonical_id = anchor_id AND link.alias_id <> anchor_id
    ) AS candidate
    CROSS JOIN LATERAL read_model.resolve_graph_node(candidate.alias_id) AS resolved
    WHERE resolved.entity_id = anchor_id;
END;
$$;
