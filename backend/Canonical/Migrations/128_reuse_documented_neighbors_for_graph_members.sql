CREATE OR REPLACE FUNCTION read_model.graph_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT ROWS 4 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN NEXT anchor_id;

    -- Resolve each documented neighbor directly. Only an unambiguous public alias resolves back to the anchor.
    RETURN QUERY
    SELECT alias.id
    FROM (
        SELECT DISTINCT neighbor.id
        FROM read_model.identity_link_neighbors(anchor_id) AS neighbor(id)
        WHERE neighbor.id <> anchor_id
    ) AS alias
    CROSS JOIN LATERAL read_model.resolve_graph_node(alias.id) AS resolved
    WHERE resolved.entity_id = anchor_id;
END;
$$;
