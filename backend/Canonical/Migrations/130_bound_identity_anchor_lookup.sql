CREATE VIEW knowledge.identity_link_candidate_endpoints AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, 'nominal_document'::text AS method
FROM knowledge.identity_candidate AS decision
WHERE decision.method = 'nominal_document' AND decision.rule_version = 2 AND decision.state = 'confirmed'
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_provider_id'
FROM knowledge.assemblee_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_hatvp_parliament_declaration'
FROM knowledge.hatvp_parliament_identity_link AS link
UNION ALL
SELECT proof.canonical_id, proof.hatvp_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT proof.canonical_id, proof.jorf_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'nominal_document'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_provider_id'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_hatvp_parliament_declaration'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.hatvp_parliament_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'government_appointment'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.government_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'senate_biography_mandates'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.senate_biography_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'documented_lobbying_career'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.lobbying_documented_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    requested record;
    anchors uuid[];
BEGIN
    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    -- Only incoming links can change this identity's anchor. Check their public proofs once below.
    IF NOT EXISTS (SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.alias_id = requested_id) THEN
        RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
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
