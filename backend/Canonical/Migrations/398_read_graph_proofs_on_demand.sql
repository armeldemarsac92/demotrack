-- Read just the requested relation. A legal-unit decision can supply both
-- an extra observation on that edge and, for a mandate, a notice batch.
CREATE FUNCTION read_model.graph_proof_key(requested bigint)
RETURNS TABLE(from_id uuid, to_id uuid, observation_id bigint, unit_id bigint, mandate_batch_id uuid)
LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
DECLARE
    relation text;
BEGIN
    SELECT k.relationship_type INTO relation FROM knowledge.graph_edge_key AS k WHERE k.edge_id = requested;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF relation = 'REGISTERED_UNDER' THEN
        RETURN QUERY
        SELECT r.organization_id, r.legal_unit_id, r.organization_observation_id, r.legal_unit_observation_id, NULL::uuid
        FROM read_model.organization_registration AS r WHERE r.edge_id = requested;
        RETURN;
    END IF;

    IF to_regclass('read_model.declared_employment_graph_edge') IS NOT NULL THEN
        IF relation = 'DECLARED_EMPLOYED_BY' THEN
            RETURN QUERY
            SELECT e.from_id, e.to_id, e.observation_id, NULL::bigint, NULL::uuid
            FROM read_model.declared_employment_graph_edge AS e
            JOIN ingestion.source AS current ON (current.key, current.revision) = (e.source, e.revision)
            WHERE e.edge_id = requested;
            RETURN;
        ELSIF relation = 'DECLARES_LOBBYING_CLIENT' THEN
            RETURN QUERY
            SELECT r.registrant_id, r.legal_unit_id, r.client_observation_id, r.legal_unit_observation_id, NULL::uuid
            FROM read_model.lobbying_client_relation AS r WHERE r.edge_id = requested;
            RETURN;
        ELSIF relation = 'MANAGES' AND EXISTS (
            SELECT FROM read_model.graph_edge AS e
            JOIN knowledge.corporate_mandate_organization AS binding ON binding.position_observation_id = e.observation_id
            WHERE e.edge_id = requested
        ) THEN
            RETURN QUERY
            SELECT m.from_id, m.to_id, m.claim_observation_id, m.legal_unit_observation_id, m.mandate_batch_id
            FROM read_model.corporate_mandate_graph_proof AS m WHERE m.edge_id = requested;
            IF FOUND THEN
                RETURN;
            END IF;
        END IF;
    END IF;

    RETURN QUERY
    SELECT e.from_id, e.to_id, e.observation_id, NULL::bigint, NULL::uuid
    FROM read_model.graph_edge AS e WHERE e.edge_id = requested AND read_model.ordinary_graph_edge_is_public(e);
END;
$$;

-- Check the exact document linked to the observation, including an annex
-- withdrawn independently of the batch.
CREATE VIEW read_model.graph_proof_document AS
SELECT o.id, o.kind, o.external_id, o.locator, o.assertion_kind, o.observed_on, o.document_references,
       b.source, b.revision, coalesce(linked.document_id, b.document_id) AS document_id
FROM ingestion.public_observation AS o
JOIN ingestion.batch AS b ON b.id = o.batch_id
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = o.id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS w WHERE w.id = coalesce(linked.document_id, b.document_id)
);

CREATE FUNCTION read_model.graph_position_supports(requested bigint, main_id bigint, origin uuid, root_id uuid, root_kind text)
RETURNS TABLE(edge_id bigint, observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 AS $$
BEGIN
    RETURN QUERY
    SELECT e.edge_id, e.observation_id
    FROM read_model.mandate_identity AS pair
    JOIN read_model.graph_edge AS e ON e.observation_id = pair.decision_observation_id AND e.fact_kind = 'position'
    WHERE pair.claim_observation_id = main_id AND pair.same_episode AND read_model.ordinary_graph_edge_is_public(e);

    IF to_regclass('read_model.consolidated_graph_position') IS NULL THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT e.edge_id, e.observation_id
    FROM (
        SELECT pair.supporting_edge_id
        FROM read_model.consolidated_graph_position AS pair
        WHERE (pair.primary_edge_id, pair.canonical_id) = (requested, origin)
          AND NOT pair.organization_position_only
          AND CASE WHEN root_kind = 'person' THEN pair.canonical_id ELSE pair.organization_anchor_id END = root_id
        UNION ALL
        SELECT pair.supporting_edge_id
        FROM read_model.current_dated_official_position_fact AS pair
        WHERE (pair.primary_edge_id, pair.primary_observation_id) = (requested, main_id)
          AND CASE WHEN root_kind = 'person' THEN EXISTS (
                  SELECT FROM read_model.graph_incidence(root_id, root_kind, 0) AS scope
                  WHERE pair.canonical_id = ANY(scope.members) AND pair.alias_id = ANY(scope.members)
              ) ELSE root_id IN (pair.organization_anchor_id, pair.organization_alias_id) OR EXISTS (
                  SELECT FROM read_model.equivalent_organization_members(root_id) AS member(id)
                  WHERE member.id IN (pair.organization_anchor_id, pair.organization_alias_id)
              ) END
    ) AS support
    JOIN read_model.graph_edge AS e ON e.edge_id = support.supporting_edge_id
    WHERE read_model.ordinary_graph_edge_is_public(e);
END;
$$;
