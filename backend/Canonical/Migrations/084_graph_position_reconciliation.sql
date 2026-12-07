CREATE TABLE knowledge.graph_documentary_position_pair (
    canonical_id uuid NOT NULL,
    alias_id uuid NOT NULL,
    primary_edge_id bigint NOT NULL REFERENCES knowledge.graph_edge_key (edge_id),
    supporting_edge_id bigint NOT NULL REFERENCES knowledge.graph_edge_key (edge_id),
    organization_anchor_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_alias_id uuid NOT NULL REFERENCES knowledge.identity (id),
    PRIMARY KEY (canonical_id, alias_id),
    FOREIGN KEY (canonical_id, alias_id)
        REFERENCES knowledge.lobbying_documented_identity_link (canonical_id, alias_id) ON DELETE CASCADE
);

CREATE INDEX graph_documentary_pair_primary_idx ON knowledge.graph_documentary_position_pair (primary_edge_id);
CREATE INDEX graph_documentary_pair_support_idx ON knowledge.graph_documentary_position_pair (supporting_edge_id);
CREATE INDEX graph_documentary_pair_org_anchor_idx ON knowledge.graph_documentary_position_pair (organization_anchor_id);
CREATE INDEX graph_documentary_pair_org_alias_idx ON knowledge.graph_documentary_position_pair (organization_alias_id);

CREATE FUNCTION knowledge.refresh_graph_documentary_position_pairs() RETURNS void
LANGUAGE sql SET jit = off AS $$
    DELETE FROM knowledge.graph_documentary_position_pair;

    -- A registry representation is a separate fact, even with the same title.
    INSERT INTO knowledge.graph_documentary_position_pair (
        canonical_id, alias_id, primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id
    )
    WITH paired AS (
        SELECT proof.canonical_id, proof.alias_id,
               proof.publisher_position_observation_id AS primary_observation_id,
               proof.registry_position_observation_id AS supporting_observation_id,
               true AS registry_management
        FROM knowledge.lobbying_documented_identity_link AS proof
        WHERE proof.registry_role_kind = 'registered_management'
        UNION ALL
        SELECT proof.canonical_id, proof.alias_id,
               proof.archived_mandate_observation_id, proof.former_position_observation_id, false
        FROM knowledge.lobbying_documented_identity_link AS proof
        WHERE proof.registry_role_kind IS NULL
    )
    SELECT pair.canonical_id, pair.alias_id, lead.edge_id, support.edge_id,
           CASE WHEN pair.registry_management THEN support.to_id ELSE lead.to_id END,
           CASE WHEN pair.registry_management THEN lead.to_id ELSE support.to_id END
    FROM paired AS pair
    JOIN read_model.graph_edge AS lead ON lead.observation_id = pair.primary_observation_id AND lead.fact_kind = 'position'
    JOIN read_model.graph_edge AS support ON support.observation_id = pair.supporting_observation_id AND support.fact_kind = 'position';
$$;

CREATE FUNCTION knowledge.project_graph_documentary_position_pairs() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.refresh_graph_documentary_position_pairs();
    RETURN NULL;
END;
$$;

-- A refresh replaces the identity links before inserting the new reconciliation
-- results. Project the graph pairs in the same transaction, including during upgrades.
CREATE TRIGGER project_graph_documentary_position_pairs
AFTER INSERT ON knowledge.lobbying_documented_identity_link
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_graph_documentary_position_pairs();

CREATE FUNCTION read_model.graph_documentary_position_pair_is_public(pair knowledge.graph_documentary_position_pair)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS proof
        JOIN read_model.graph_edge AS lead ON lead.edge_id = pair.primary_edge_id
        JOIN read_model.graph_edge AS support ON support.edge_id = pair.supporting_edge_id
        WHERE (proof.canonical_id, proof.alias_id) = (pair.canonical_id, pair.alias_id)
          AND NOT read_model.identity_link_excluded(pair.canonical_id, pair.alias_id)
          AND read_model.graph_edge_is_public(lead) AND read_model.graph_edge_is_public(support)
          AND support.from_id = pair.alias_id
          AND (lead.from_id = pair.canonical_id OR EXISTS (
              SELECT FROM read_model.lobbying_documented_identity_proof AS publisher
              WHERE (publisher.canonical_id, publisher.alias_id) = (pair.canonical_id, lead.from_id)
                AND publisher.registry_role_kind IS NULL
                AND NOT read_model.identity_link_excluded(publisher.canonical_id, publisher.alias_id)
          ) OR EXISTS (
              SELECT FROM read_model.assemblee_identity_link_evidence AS parliament
              WHERE (parliament.canonical_id, parliament.alias_id) = (pair.canonical_id, lead.from_id)
                AND NOT read_model.identity_link_excluded(parliament.canonical_id, parliament.alias_id)
          ))
    );
END;
$$;

CREATE VIEW read_model.documented_graph_position_pair AS
SELECT pair.*
FROM knowledge.graph_documentary_position_pair AS pair
WHERE read_model.graph_documentary_position_pair_is_public(pair);

-- The documentary organizations are scoped to one published role. A current
-- management pair points at the registered unit and an exact mandate pair at
-- the archived chamber. Leave other organization profiles and their data intact.
CREATE FUNCTION read_model.documented_graph_organization_anchor(requested_id uuid) RETURNS uuid
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (array_agg(candidate.organization_anchor_id))[1]
    FROM (
        SELECT DISTINCT pair.organization_anchor_id
        FROM read_model.documented_graph_position_pair AS pair
        WHERE pair.organization_alias_id = requested_id AND pair.organization_anchor_id <> requested_id
        LIMIT 2
    ) AS candidate
    HAVING count(*) = 1;
$$;

CREATE VIEW read_model.consolidated_graph_position AS
SELECT pair.primary_edge_id, pair.supporting_edge_id, pair.canonical_id,
       pair.organization_anchor_id, pair.organization_alias_id
FROM read_model.documented_graph_position_pair AS pair
WHERE pair.organization_alias_id = pair.organization_anchor_id
   OR NOT EXISTS (
       SELECT FROM knowledge.graph_documentary_position_pair AS alternative
       WHERE alternative.organization_alias_id = pair.organization_alias_id
         AND alternative.organization_anchor_id <> pair.organization_anchor_id
   )
   OR read_model.documented_graph_organization_anchor(pair.organization_alias_id) = pair.organization_anchor_id;

CREATE FUNCTION read_model.graph_documentary_positions(node_id uuid, node_kind text)
RETURNS SETOF read_model.consolidated_graph_position
LANGUAGE plpgsql STABLE STRICT ROWS 4 SET jit = off AS $$
BEGIN
    IF node_kind = 'person' THEN
        RETURN QUERY SELECT pair.* FROM read_model.consolidated_graph_position AS pair WHERE pair.canonical_id = node_id;
    ELSIF node_kind = 'organization' THEN
        RETURN QUERY SELECT pair.* FROM read_model.consolidated_graph_position AS pair WHERE pair.organization_anchor_id = node_id;
    END IF;
END;
$$;

CREATE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
DECLARE
    registered record;
    requested record;
    anchor_id uuid;
BEGIN
    SELECT stored.kind, stored.source INTO registered FROM knowledge.identity AS stored WHERE stored.id = requested_id;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    -- These source-person keys take part only in the documentary links. The
    -- unique alias column makes this an indexed lookup of the published proof.
    IF registered.kind <> 'organization' AND registered.source NOT IN ('documented-transitions', 'lobbying') THEN
        RETURN QUERY SELECT * FROM read_model.resolve_graph_node(requested_id);
        RETURN;
    END IF;

    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF registered.kind = 'organization' THEN
        anchor_id := read_model.documented_graph_organization_anchor(requested_id);
    ELSE
        SELECT proof.canonical_id INTO anchor_id
        FROM read_model.lobbying_documented_identity_proof AS proof
        WHERE proof.alias_id = requested_id
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id);
    END IF;
    IF anchor_id IS NOT NULL THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor_id LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;

    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;

SELECT knowledge.refresh_graph_documentary_position_pairs();

CREATE FUNCTION read_model.public_graph_person_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT ROWS 4 SET jit = off AS $$
    SELECT DISTINCT alias.id
    FROM read_model.identity_link_neighbors(anchor_id) AS alias(id)
    JOIN LATERAL read_model.resolve_public_graph_node(alias.id) AS resolved ON resolved.entity_id = anchor_id;
$$;

CREATE FUNCTION read_model.public_graph_relationship_type(edge read_model.graph_edge) RETURNS text
LANGUAGE sql STABLE STRICT AS $$
    SELECT CASE WHEN (edge).source = 'documented-transitions' AND (edge).fact_kind = 'position'
        AND (edge).relationship_type = 'HOLDS_POSITION_AT' AND EXISTS (
            SELECT FROM ingestion.position_observation AS role
            WHERE role.observation_id = (edge).observation_id
              AND role.position_kind IN ('association_governance', 'association_management')
        )
        THEN 'MANAGES' ELSE (edge).relationship_type END;
$$;

CREATE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge) RETURNS boolean
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT read_model.graph_edge_is_public(edge)
       AND CASE WHEN (edge).source = 'hatvp' AND (edge).relationship_type = 'HOLDS_POSITION_AT'
           THEN NOT EXISTS (
               SELECT FROM read_model.declared_parliamentary_employment AS employment
               WHERE employment.observation_id = (edge).observation_id
           )
           ELSE true END;
$$;
