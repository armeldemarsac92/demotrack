CREATE FUNCTION read_model.identity_link_excluded(first_id uuid, second_id uuid, ignored_methods text[]) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    first_partners uuid[];
    second_partners uuid[];
BEGIN
    -- In the common case there have been no active exclusions.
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
        WITH RECURSIVE blocked AS MATERIALIZED (
            SELECT first_id AS endpoint_id, second_id AS neighbor_id, partner AS blocked_id
            FROM unnest(first_partners) AS partner
            UNION ALL
            SELECT second_id, first_id, partner
            FROM unnest(second_partners) AS partner
        ), reachable(endpoint_id, visited_id) AS (
            SELECT DISTINCT endpoint_id, neighbor_id
            FROM blocked
            UNION
            -- A link incident to a denied endpoint also has to be kept out of
            -- publication when that link would connect it to its denied partner.
            -- Walk the documentary links with directly denied pairs removed.
            SELECT walk.endpoint_id, neighbor.id
            FROM reachable AS walk
            CROSS JOIN LATERAL read_model.identity_link_neighbors(walk.visited_id, ignored_methods) AS neighbor(id)
            WHERE neighbor.id <> walk.endpoint_id AND NOT EXISTS (
                SELECT FROM knowledge.identity_exclusion_partners(walk.visited_id) AS partner WHERE partner = neighbor.id
            )
        )
        SELECT FROM reachable
        WHERE (endpoint_id = first_id AND visited_id = ANY(first_partners))
           OR (endpoint_id = second_id AND visited_id = ANY(second_partners))
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_excluded(first_id uuid, second_id uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.identity_link_excluded(first_id, second_id, ARRAY[]::text[]);
$$;

CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(
    canonical uuid, alias uuid, independent_only boolean, ignored_methods text[])
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    proof_view regclass;
BEGIN
    IF read_model.identity_link_excluded(canonical, alias, ignored_methods) THEN
        RETURN;
    END IF;

    FOR proof_view IN
        SELECT DISTINCT CASE WHEN independent_only
                       THEN coalesce(adapter.independent_proof_view, adapter.proof_view)
                       ELSE adapter.proof_view END
        FROM knowledge.identity_publication_link AS projected
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE (projected.canonical_id, projected.alias_id) = (canonical, alias)
          AND adapter.proof_view IS NOT NULL AND projected.method <> ALL(ignored_methods)
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT * FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = ($1, $2) AND proof.method <> ALL($3)', proof_view
        ) USING canonical, alias, ignored_methods;
    END LOOP;
END;
$$;

CREATE FUNCTION read_model.identity_link_closes_cycle(canonical_id uuid, alias_id uuid, independent_only boolean, ignored_methods text[])
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN EXISTS (
        WITH RECURSIVE reachable(id) AS (
            VALUES ($1)
            UNION
            SELECT edge.canonical_id
            FROM reachable
            JOIN knowledge.identity_publication_link AS edge ON edge.alias_id = reachable.id
            WHERE reachable.id <> $2 AND edge.method <> ALL($4)
              AND EXISTS (
                  SELECT FROM read_model.visible_identity_links_for_pair(edge.canonical_id, edge.alias_id, $3, $4)
              )
        )
        SELECT FROM reachable WHERE id = $2
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_closes_cycle(canonical_id uuid, alias_id uuid, independent_only boolean)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.identity_link_closes_cycle(canonical_id, alias_id, independent_only, ARRAY[]::text[]);
$$;

CREATE FUNCTION knowledge.regional_mandate_representative(person uuid)
RETURNS uuid LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    member uuid := person;
    anchors uuid[];
    ignored_methods constant text[] := ARRAY['official_position_affiliation'];
    visited uuid[] := ARRAY[person];
BEGIN
    LOOP
        SELECT ARRAY(
            SELECT DISTINCT link.canonical_id
            FROM knowledge.identity_publication_link AS link
            WHERE link.alias_id = member AND link.method <> ALL(ignored_methods)
              AND EXISTS (
                  SELECT FROM read_model.visible_identity_links_for_pair(
                      link.canonical_id, link.alias_id, true, ignored_methods)
              )
            LIMIT 2
        ) INTO anchors;
        IF cardinality(anchors) <> 1 THEN
            RETURN member;
        END IF;
        IF read_model.identity_link_closes_cycle(anchors[1], member, true, ignored_methods) OR EXISTS (
            SELECT FROM unnest(visited) AS neighbor(id)
            WHERE read_model.identity_link_excluded(anchors[1], neighbor.id, ignored_methods)
        ) THEN
            RETURN person;
        END IF;
        member := anchors[1];
        visited := array_append(visited, member);
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.regional_mandate_shortlist(
    endpoint_id bigint, requested_block text, peer_competition_scope text DEFAULT NULL)
RETURNS TABLE (person_id uuid, representative_id uuid, observation_id bigint)
LANGUAGE plpgsql STABLE SET jit = off AS $$
DECLARE
    endpoint knowledge.official_affiliation_matching_input;
    hit record;
    seen uuid[] := '{}';
    last_person text := '';
    other_role text;
BEGIN
    SELECT * INTO endpoint FROM knowledge.official_public_affiliation_by_id(endpoint_id);
    IF NOT FOUND OR NOT endpoint.elected_mandate OR requested_block IS NULL OR requested_block IS DISTINCT FROM
        knowledge.regional_mandate_block(endpoint.name_key, endpoint.institution_key,
            endpoint.normalized_title, endpoint.mandate_start)
    THEN
        RETURN;
    END IF;

    other_role := CASE endpoint.affiliation_identity_role WHEN 'reference' THEN 'mention' ELSE 'reference' END;
    LOOP
        SELECT entry.representative, proof.person_id, proof.observation_id
        INTO hit
        FROM knowledge.reconciliation_candidate_evidence AS entry
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
              = ('public', 'regional-mandate', other_role, requested_block)
          AND entry.representative > last_person COLLATE "C"
          AND proof.elected_mandate AND proof.affiliation_identity_role = other_role
          AND proof.person_id::text = entry.representative
          AND (proof.name_key, proof.institution_key, proof.normalized_title, proof.mandate_start) =
              (endpoint.name_key, endpoint.institution_key, endpoint.normalized_title, endpoint.mandate_start)
          AND proof.source <> endpoint.source AND proof.person_id <> endpoint.person_id
          AND proof.document_sha256 <> endpoint.document_sha256
          AND (peer_competition_scope IS NULL OR proof.competition_scope = peer_competition_scope)
        ORDER BY entry.representative, entry.observation_id
        LIMIT 1;
        EXIT WHEN NOT FOUND;

        -- Seek past this person's other attestations in the same block.
        last_person := hit.representative;
        person_id := hit.person_id;
        observation_id := hit.observation_id;
        representative_id := knowledge.regional_mandate_representative(hit.person_id);
        RETURN NEXT;

        IF NOT representative_id = ANY(seen) THEN
            seen := array_append(seen, representative_id);
            EXIT WHEN cardinality(seen) = 21;
        END IF;
    END LOOP;
END;
$$;
