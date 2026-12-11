-- Keep the publication views behind point lookups. Inlining them for every
-- endpoint and direction makes even a small adjacency page expensive to plan.
CREATE FUNCTION read_model.resolve_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1
AS $$
DECLARE
    requested record;
    anchors uuid[];
BEGIN
    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT ARRAY (
        SELECT DISTINCT link.canonical_id
        FROM read_model.identity_link AS link
        WHERE link.alias_id = requested_id
        LIMIT 2
    ) INTO anchors;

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

CREATE FUNCTION read_model.graph_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT ROWS 4
AS $$
BEGIN
    RETURN NEXT anchor_id;

    RETURN QUERY
    SELECT alias.alias_id
    FROM (
        SELECT DISTINCT link.alias_id FROM read_model.identity_link AS link WHERE link.canonical_id = anchor_id
    ) AS alias
    CROSS JOIN LATERAL read_model.resolve_graph_node(alias.alias_id) AS resolved
    WHERE resolved.entity_id = anchor_id AND alias.alias_id <> anchor_id;
END;
$$;
