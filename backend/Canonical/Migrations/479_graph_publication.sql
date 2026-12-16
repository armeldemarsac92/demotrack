-- On restored databases both resolvers already check published_identity
-- for the requested node and the preferred anchor. The native graph has
-- a single resolver. Use the same publication contract for both endpoints.
DO $migration$
BEGIN
    IF to_regclass('read_model.consolidated_graph_position') IS NOT NULL THEN RETURN; END IF;

    CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
    RETURNS TABLE(entity_id uuid, kind text, display_name text)
    LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $node$
    DECLARE
        requested record;
        anchor uuid;
    BEGIN
        SELECT i.entity_id, i.kind, i.display_name INTO requested
        FROM read_model.published_identity AS i WHERE i.entity_id = requested_id LIMIT 1;
        IF NOT FOUND THEN RETURN; END IF;

        IF requested.kind = 'organization' THEN
            SELECT (array_agg(binding.alias_id))[1] INTO anchor
            FROM read_model.lobbying_legal_unit_identity_evidence AS binding
            WHERE binding.canonical_id = requested_id HAVING count(*) = 1;
        ELSE
            anchor := read_model.directory_visible_anchor(requested_id);
        END IF;
        IF anchor <> requested_id THEN
            RETURN QUERY
            SELECT i.entity_id, i.kind, i.display_name
            FROM read_model.published_identity AS i WHERE i.entity_id = anchor LIMIT 1;
            IF FOUND THEN RETURN; END IF;
        END IF;
        RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
    END;
    $node$;
END;
$migration$;

CREATE OR REPLACE FUNCTION read_model.graph_incidence(root_id uuid, root_kind text, after_id bigint)
RETURNS TABLE(members uuid[], hidden bigint[], additional bigint[])
LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
DECLARE
    offices uuid[];
    restored boolean := to_regclass('knowledge.identity_publication_link') IS NOT NULL;
BEGIN
    members := ARRAY[root_id];
    hidden := '{}';
    additional := '{}';
    IF restored THEN
        IF root_kind = 'person' THEN
            members := members || ARRAY(SELECT read_model.public_graph_person_members(root_id));
        ELSE
            offices := members || ARRAY(SELECT read_model.equivalent_organization_members(root_id));
            members := offices || ARRAY(
                SELECT pair.organization_alias_id FROM read_model.consolidated_graph_position AS pair
                WHERE NOT pair.organization_position_only AND pair.organization_anchor_id = root_id
            );
            -- A corroborated office need not be a global organisation alias.
            additional := ARRAY(
                SELECT DISTINCT pair.primary_edge_id
                FROM read_model.current_dated_official_position_fact AS pair
                WHERE pair.organization_alias_id = ANY(offices) AND pair.organization_anchor_id <> ALL(members)
                  AND pair.primary_edge_id > after_id
            );
        END IF;

        hidden := ARRAY(
            SELECT pair.supporting_edge_id FROM read_model.consolidated_graph_position AS pair
            WHERE pair.supporting_edge_id > after_id AND NOT pair.organization_position_only
              AND CASE WHEN root_kind = 'person' THEN pair.canonical_id = root_id
                       ELSE pair.organization_anchor_id = root_id END
            UNION ALL
            SELECT pair.supporting_edge_id FROM knowledge.dated_official_position_fact AS pair
            WHERE pair.supporting_edge_id > after_id
              AND CASE WHEN root_kind = 'person'
                       THEN pair.canonical_id = ANY(members) AND pair.alias_id = ANY(members)
                       ELSE pair.organization_anchor_id = ANY(offices) OR pair.organization_alias_id = ANY(offices) END
        );
    ELSIF root_kind = 'person' THEN
        members := members || ARRAY(
            SELECT alias_id FROM read_model.current_person_link WHERE canonical_id = root_id
        );
    END IF;
    IF root_kind = 'organization' AND EXISTS (
        SELECT FROM knowledge.identity_candidate AS link WHERE link.subject_id = root_id
          AND link.method = 'exact_legal_unit_siren' AND link.rule_version = 1 AND link.state = 'confirmed'
    ) THEN
        members := members || ARRAY(
            SELECT (array_agg(link.canonical_id))[1]
            FROM read_model.lobbying_legal_unit_identity_evidence AS link
            WHERE link.alias_id = root_id HAVING count(*) = 1
        );
    END IF;
    -- An edge can be reached from either endpoint. The root was already
    -- resolved, as were the aliases returned by public_graph_person_members.
    members := ARRAY(
        SELECT DISTINCT member FROM unnest(members) AS candidate(member)
        WHERE member = root_id OR (restored AND root_kind = 'person') OR EXISTS (
            SELECT FROM read_model.resolve_public_graph_node(member) WHERE entity_id = root_id
        )
    );
    RETURN NEXT;
END;
$$;
