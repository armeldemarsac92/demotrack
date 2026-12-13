-- A person resolves to a different person through a projected pair oriented toward its anchor.
-- The resolver already reads the proof when both adapters use the same view. Keep the separate
-- neighbor check for pairs with an independent neighbor view.
CREATE OR REPLACE FUNCTION read_model.public_graph_person_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT ROWS 4 SET jit = off AS $$
    WITH projected_aliases AS MATERIALIZED (
        SELECT projected.alias_id, bool_and(adapter.neighbor_view IS NOT DISTINCT FROM adapter.proof_view) AS shares_proof
        FROM knowledge.identity_publication_link AS projected
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE projected.canonical_id = anchor_id AND projected.alias_id <> anchor_id
        GROUP BY projected.alias_id
    ), additional_neighbors AS MATERIALIZED (
        SELECT neighbor.id FROM read_model.identity_link_neighbors(
            CASE WHEN EXISTS (SELECT FROM projected_aliases WHERE NOT shares_proof) THEN anchor_id END) AS neighbor(id)
    )
    SELECT projected.alias_id
    FROM projected_aliases AS projected
    JOIN LATERAL read_model.resolve_public_graph_node(projected.alias_id) AS resolved ON resolved.entity_id = anchor_id
    WHERE projected.shares_proof OR EXISTS (SELECT FROM additional_neighbors WHERE id = projected.alias_id);
$$;
