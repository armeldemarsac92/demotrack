CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF (edge).source = 'hatvp' AND (edge).relationship_type = 'HOLDS_POSITION_AT' THEN
        -- The public proof view only contains rows from this projection.
        IF EXISTS (
            SELECT FROM read_model.projected_declared_parliamentary_employment AS candidate
            WHERE candidate.observation_id = (edge).observation_id
        ) THEN
            RETURN read_model.graph_edge_is_public(edge) AND NOT EXISTS (
                SELECT FROM read_model.declared_parliamentary_employment AS employment
                WHERE employment.observation_id = (edge).observation_id
            );
        END IF;
    END IF;
    RETURN read_model.graph_edge_is_public(edge);
END;
$$;

CREATE OR REPLACE FUNCTION read_model.government_identity_allows_members(
    anchor_id uuid, decision_subject_id uuid, declarant_id uuid
) RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    WITH exclusions AS MATERIALIZED (
        SELECT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) AS active
    )
    SELECT NOT EXISTS (
        SELECT FROM knowledge.identity AS canonical
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = canonical.source AND withdrawal.scope = 'observation'
          AND withdrawal.external_id = 'canonical:person:' || canonical.source_entity_id
        WHERE canonical.id = anchor_id
    )
    -- One member's exclusion also invalidates the companion link.
    AND CASE WHEN exclusions.active THEN NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(anchor_id) AS partner
        WHERE partner IN (declarant_id, decision_subject_id)
    ) AND NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(declarant_id) AS partner WHERE partner = decision_subject_id
    ) ELSE true END
    AND NOT EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence AS established
        WHERE ((established.alias_id IN (anchor_id, declarant_id, decision_subject_id)
                AND established.canonical_id <> anchor_id)
            OR established.canonical_id IN (declarant_id, decision_subject_id))
          AND CASE WHEN exclusions.active THEN NOT EXISTS (
              SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
              WHERE partner = established.alias_id
          ) ELSE true END
    )
    AND NOT EXISTS (
        SELECT FROM read_model.hatvp_parliament_identity_link_evidence AS established
        WHERE established.alias_id = declarant_id
          AND CASE WHEN exclusions.active THEN NOT EXISTS (
              SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
              WHERE partner = established.alias_id
          ) ELSE true END
    )
    FROM exclusions;
$$;
