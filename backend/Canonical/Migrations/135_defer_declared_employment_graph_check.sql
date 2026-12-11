CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF (edge).source = 'hatvp' AND (edge).relationship_type = 'HOLDS_POSITION_AT' THEN
        RETURN read_model.graph_edge_is_public(edge) AND NOT EXISTS (
            SELECT FROM read_model.declared_parliamentary_employment AS employment
            WHERE employment.observation_id = (edge).observation_id
        );
    END IF;

    RETURN read_model.graph_edge_is_public(edge);
END;
$$;
