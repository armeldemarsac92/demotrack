CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_ids uuid[], ignored_methods text[])
RETURNS TABLE (member_id uuid, neighbor_id uuid)
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    adapter record;
BEGIN
    FOR adapter IN
        SELECT registered.method,
               -- Reuse the prepared proof for singleton traversals of the same view.
               -- A batch retains its set-based visibility lookup.
               CASE WHEN cardinality(member_ids) = 1 AND registered.neighbor_view = registered.proof_view
                         AND registered.pair_lookup IS NOT NULL
                    THEN format('%s(pair.canonical_id, pair.alias_id)', registered.pair_lookup)
                    ELSE registered.neighbor_view::text END AS lookup
        FROM (
            SELECT method FROM knowledge.identity_publication_link WHERE alias_id = ANY(member_ids)
            UNION
            SELECT method FROM knowledge.identity_publication_link WHERE canonical_id = ANY(member_ids)
        ) AS adjacent
        JOIN knowledge.identity_publication_proof_adapter AS registered USING (method)
        WHERE registered.method <> ALL(ignored_methods)
    LOOP
        RETURN QUERY EXECUTE format($lookup$
            SELECT pair.member_id, pair.neighbor_id
            FROM (
                SELECT canonical_id, alias_id, alias_id AS member_id, canonical_id AS neighbor_id
                FROM knowledge.identity_publication_link WHERE alias_id = ANY($1) AND method = $2
                UNION ALL
                SELECT canonical_id, alias_id, canonical_id AS member_id, alias_id AS neighbor_id
                FROM knowledge.identity_publication_link WHERE canonical_id = ANY($1) AND method = $2
            ) AS pair
            CROSS JOIN LATERAL (
                SELECT FROM %s AS proof
                WHERE (proof.canonical_id, proof.alias_id) = (pair.canonical_id, pair.alias_id)
                LIMIT 1
            ) AS visible
        $lookup$, adapter.lookup) USING member_ids, adapter.method;
    END LOOP;
END;
$$;
