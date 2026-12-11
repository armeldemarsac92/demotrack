ALTER TABLE knowledge.identity_publication_proof_adapter
    ALTER COLUMN proof_view DROP NOT NULL,
    ADD COLUMN neighbor_view regclass;

-- A neighbor view checks the current source evidence without applying the
-- exclusion traversal that is about to use it. A public adapter can impose
-- additional publication rules on the same pair.
INSERT INTO knowledge.identity_publication_proof_adapter (method, neighbor_view) VALUES
    ('nominal_document', 'read_model.nominal_identity_link_evidence'::regclass),
    ('exact_provider_id', 'read_model.assemblee_identity_link_evidence'::regclass),
    ('exact_hatvp_parliament_declaration', 'read_model.hatvp_parliament_identity_link_evidence'::regclass),
    ('government_appointment', 'read_model.government_identity_link_evidence'::regclass),
    ('senate_biography_mandates', 'read_model.senate_biography_identity_link_evidence'::regclass),
    ('documented_lobbying_career', 'read_model.lobbying_documented_identity_link_evidence'::regclass),
    ('official_position_affiliation', 'read_model.official_position_affiliation_link_evidence'::regclass),
    ('named_document_citation', 'read_model.publishable_named_document_citation_link'::regclass)
ON CONFLICT (method) DO UPDATE SET neighbor_view = EXCLUDED.neighbor_view;

ALTER TABLE knowledge.identity_publication_proof_adapter
    ALTER COLUMN neighbor_view SET NOT NULL;

CREATE FUNCTION read_model.identity_link_neighbors(member_id uuid, ignored_methods text[]) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    adapter record;
BEGIN
    FOR adapter IN
        SELECT registered.method, registered.neighbor_view
        FROM (
            SELECT method FROM knowledge.identity_publication_link WHERE alias_id = member_id
            UNION
            SELECT method FROM knowledge.identity_publication_link WHERE canonical_id = member_id
        ) AS adjacent
        JOIN knowledge.identity_publication_proof_adapter AS registered USING (method)
        WHERE registered.method <> ALL(ignored_methods)
    LOOP
        RETURN QUERY EXECUTE format($lookup$
            SELECT pair.neighbor_id
            FROM (
                SELECT canonical_id, alias_id, canonical_id AS neighbor_id
                FROM knowledge.identity_publication_link WHERE alias_id = $1 AND method = $2
                UNION ALL
                SELECT canonical_id, alias_id, alias_id AS neighbor_id
                FROM knowledge.identity_publication_link WHERE canonical_id = $1 AND method = $2
            ) AS pair
            WHERE EXISTS (
                SELECT FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = (pair.canonical_id, pair.alias_id)
            )
        $lookup$, adapter.neighbor_view) USING member_id, adapter.method;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT AS $$
    SELECT * FROM read_model.identity_link_neighbors(member_id, '{}');
$$;

CREATE OR REPLACE FUNCTION read_model.documentary_exclusion_applies(
    first_id uuid, second_id uuid, candidates knowledge.lobbying_documented_identity_link[])
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    first_partners uuid[];
    second_partners uuid[];
BEGIN
    IF NOT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) THEN
        RETURN false;
    END IF;

    first_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(first_id));
    second_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(second_id));
    IF second_id = ANY(first_partners) OR first_id = ANY(second_partners) THEN
        RETURN true;
    END IF;
    IF cardinality(first_partners) = 0 AND cardinality(second_partners) = 0 THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        WITH RECURSIVE blocked(endpoint_id, visited_id, blocked_id) AS (
            SELECT first_id, second_id, partner FROM unnest(first_partners) AS partner
            UNION ALL
            SELECT second_id, first_id, partner FROM unnest(second_partners) AS partner
        ), reachable(endpoint_id, visited_id) AS (
            SELECT DISTINCT endpoint_id, visited_id FROM blocked
            UNION
            SELECT walk.endpoint_id, neighbor.id
            FROM reachable AS walk
            CROSS JOIN LATERAL (
                -- The incoming documentary batch replaces its previous links.
                SELECT * FROM read_model.identity_link_neighbors(walk.visited_id, ARRAY['documented_lobbying_career'])
                UNION ALL
                SELECT CASE WHEN link.canonical_id = walk.visited_id THEN link.alias_id ELSE link.canonical_id END
                FROM unnest(candidates) AS link
                WHERE walk.visited_id IN (link.canonical_id, link.alias_id)
            ) AS neighbor(id)
            WHERE neighbor.id <> walk.endpoint_id AND NOT EXISTS (
                SELECT FROM knowledge.identity_exclusion_partners(walk.visited_id) AS partner WHERE partner = neighbor.id
            )
        )
        SELECT FROM reachable AS walk
        JOIN blocked ON (blocked.endpoint_id, blocked.blocked_id) = (walk.endpoint_id, walk.visited_id)
    );
END;
$$;
