-- Find candidates through the member indexes before opening the publication views.
CREATE FUNCTION read_model.organization_legal_graph_edges_at(
    member_id uuid, outgoing boolean, after_edge_id bigint, selected_edge_ids bigint[], requested_type text
)
RETURNS SETOF read_model.organization_legal_graph_edge
LANGUAGE plpgsql STABLE STRICT ROWS 8 SET jit = off AS $$
DECLARE
    candidates bigint[];
BEGIN
    SELECT ARRAY(
        SELECT candidate.edge_id
        FROM (
            SELECT registration.edge_id FROM knowledge.organization_registration AS registration
            WHERE outgoing AND registration.organization_id = member_id AND requested_type IN ('', 'REGISTERED_UNDER')
            UNION ALL
            SELECT registration.edge_id FROM knowledge.organization_registration AS registration
            WHERE NOT outgoing AND registration.legal_unit_id = member_id AND requested_type IN ('', 'REGISTERED_UNDER')
            UNION ALL
            SELECT relation.edge_id FROM knowledge.lobbying_client_relation AS relation
            WHERE outgoing AND relation.registrant_id = member_id AND requested_type IN ('', 'DECLARES_LOBBYING_CLIENT')
            UNION ALL
            SELECT relation.edge_id FROM knowledge.lobbying_client_relation AS relation
            WHERE NOT outgoing AND relation.legal_unit_id = member_id AND requested_type IN ('', 'DECLARES_LOBBYING_CLIENT')
        ) AS candidate
        WHERE candidate.edge_id > after_edge_id
          AND (cardinality(selected_edge_ids) = 0 OR candidate.edge_id = ANY(selected_edge_ids))
    ) INTO candidates;
    IF cardinality(candidates) = 0 THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT visible.*
    FROM unnest(candidates) AS candidate(edge_id)
    CROSS JOIN LATERAL (
        SELECT edge.* FROM read_model.organization_legal_graph_edge AS edge
        WHERE edge.edge_id = candidate.edge_id
          AND (requested_type = '' OR edge.relationship_type = requested_type)
        OFFSET 0
    ) AS visible;
END;
$$;

CREATE FUNCTION read_model.corporate_mandate_graph_edges_at(
    member_id uuid, outgoing boolean, after_edge_id bigint, selected_edge_ids bigint[], requested_type text
)
RETURNS SETOF read_model.corporate_mandate_graph_edge
LANGUAGE plpgsql STABLE STRICT ROWS 8 SET jit = off AS $$
DECLARE
    candidates bigint[];
BEGIN
    SELECT ARRAY(
        SELECT candidate.edge_id
        FROM (
            SELECT edge.edge_id, edge.source, edge.fact_kind, edge.relationship_type
            FROM read_model.graph_edge AS edge
            JOIN knowledge.corporate_mandate_organization AS mandate ON mandate.position_observation_id = edge.observation_id
            WHERE outgoing AND edge.from_id = member_id
            UNION ALL
            SELECT edge.edge_id, edge.source, edge.fact_kind, edge.relationship_type
            FROM knowledge.corporate_mandate_organization AS mandate
            JOIN read_model.graph_edge AS edge ON edge.observation_id = mandate.position_observation_id
            WHERE NOT outgoing AND mandate.legal_unit_id = member_id
        ) AS candidate
        WHERE candidate.source = 'hatvp' AND candidate.fact_kind = 'position' AND candidate.relationship_type = 'MANAGES'
          AND requested_type IN ('', 'MANAGES') AND candidate.edge_id > after_edge_id
          AND (cardinality(selected_edge_ids) = 0 OR candidate.edge_id = ANY(selected_edge_ids))
    ) INTO candidates;
    IF cardinality(candidates) = 0 THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT visible.*
    FROM unnest(candidates) AS candidate(edge_id)
    CROSS JOIN LATERAL (
        SELECT edge.* FROM read_model.corporate_mandate_graph_edge AS edge
        WHERE edge.edge_id = candidate.edge_id
        OFFSET 0
    ) AS visible;
END;
$$;
