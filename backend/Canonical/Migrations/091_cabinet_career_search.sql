CREATE OR REPLACE FUNCTION read_model.career_pair(anchor_id uuid, mode text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date)
RETURNS bigint[] LANGUAGE plpgsql STABLE AS $$
DECLARE
    members uuid[];
    matched_positions bigint[];
BEGIN
    IF NOT read_model.career_identity_is_current(anchor_id) THEN
        RETURN NULL;
    END IF;

    -- Only known exact links can affect grouping. Most source identities have no aliases.
    IF EXISTS (SELECT FROM knowledge.assemblee_identity_link AS link WHERE anchor_id IN (link.canonical_id, link.alias_id))
       OR EXISTS (SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = anchor_id AND link.state = 'confirmed')
       OR EXISTS (
           SELECT FROM knowledge.lobbying_documented_identity_link AS link
           WHERE link.canonical_id = anchor_id OR link.alias_id = anchor_id
       )
    THEN
        IF NOT EXISTS (SELECT FROM read_model.resolve_graph_node(anchor_id) AS resolved WHERE resolved.entity_id = anchor_id) THEN
            RETURN NULL;
        END IF;
        SELECT array_agg(member) INTO members
        FROM read_model.graph_members(anchor_id) AS member
        WHERE read_model.career_identity_is_current(member);
    ELSE
        members := ARRAY[anchor_id];
    END IF;

    IF mode = 'cabinet-to-lobbying' THEN
        SELECT ARRAY[link.former_position_observation_id, link.publisher_position_observation_id, link.registry_position_observation_id]
        INTO matched_positions
        FROM read_model.lobbying_documented_identity_proof AS link
        JOIN read_model.identity_link AS visible ON (visible.canonical_id, visible.alias_id) = (link.canonical_id, link.alias_id)
            AND visible.method = 'lobbying_documented_cabinet'
        WHERE link.canonical_id = anchor_id AND link.cabinet_decision_observation_id IS NOT NULL
          AND link.alias_id = ANY(members)
          AND EXISTS (
              SELECT FROM read_model.career_fact AS fact
              WHERE fact.observation_id IN (link.former_position_observation_id,
                    link.publisher_position_observation_id, link.registry_position_observation_id)
                AND (source_key IS NULL OR fact.source = source_key)
                AND (role_kind IS NULL OR fact.position_kind = role_kind)
                AND (sector_key IS NULL OR fact.documented_sector = sector_key)
                AND (proof_kind IS NULL OR fact.assertion_kind = proof_kind)
                AND (target_org IS NULL OR fact.organization_id = target_org OR (
                    fact.observation_id IN (link.publisher_position_observation_id, link.registry_position_observation_id) AND EXISTS (
                        SELECT FROM read_model.legal_unit AS unit
                        WHERE unit.siren = link.siren AND unit.entity_id = target_org
                    )
                ))
                AND (from_date IS NULL OR fact.window_end >= from_date)
                AND (to_date IS NULL OR fact.window_start <= to_date)
          )
        ORDER BY link.cabinet_decision_observation_id, link.registry_position_observation_id
        LIMIT 1;

        IF matched_positions IS NOT NULL THEN
            RETURN matched_positions;
        END IF;
    END IF;

    WITH roles AS MATERIALIZED (
        SELECT fact.*,
               CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
                    ELSE fact.documented_sector END AS sector,
               (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                    SELECT FROM read_model.legal_unit AS unit
                    WHERE unit.siren = verified.siren AND unit.entity_id = target_org LIMIT 1
               )) AS organization_matches
        FROM read_model.career_fact AS fact
        JOIN ingestion.source AS active ON (active.key, active.revision) = (fact.source, fact.revision)
        LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
            AS verified ON true
        WHERE fact.person_id = ANY(members) AND read_model.career_position_is_public(fact.observation_id)
          AND CASE WHEN fact.source IN ('documented-transitions', 'lobbying')
              THEN NOT read_model.is_redundant_documented_position(anchor_id, fact.person_id, fact.observation_id)
              ELSE true END
          AND CASE mode
              WHEN 'institutional' THEN fact.institutional
              WHEN 'cabinet-to-lobbying' THEN fact.cabinet OR fact.lobbying
              WHEN 'collaboration-to-lobbying' THEN fact.collaboration OR fact.lobbying
              ELSE fact.documented_sector IN ('public', 'private') OR fact.bodacc_candidate
          END
    ), filtered AS MATERIALIZED (
        SELECT roles.*, organization_matches
            AND (source_key IS NULL OR roles.source = source_key)
            AND (role_kind IS NULL OR roles.position_kind = role_kind)
            AND (sector_key IS NULL OR roles.sector = sector_key)
            AND (proof_kind IS NULL OR roles.assertion_kind = proof_kind)
            AND (from_date IS NULL OR roles.window_end >= from_date)
            AND (to_date IS NULL OR roles.window_start <= to_date) AS matches_filters
        FROM roles
    )
    SELECT ARRAY[first.observation_id, second.observation_id] INTO matched_positions
    FROM filtered AS first
    JOIN filtered AS second ON first.observation_id <> second.observation_id
    WHERE CASE mode
        WHEN 'institutional' THEN first.matches_filters AND second.matches_filters
            AND first.observation_id < second.observation_id
            AND (first.position_key <> second.position_key OR first.institution_key <> second.institution_key)
            AND (first.institution_key, first.normalized_title) <> (second.institution_key, second.normalized_title)
        WHEN 'mixed' THEN first.sector = 'public' AND second.sector = 'private'
        WHEN 'public-to-private' THEN first.sector = 'public' AND second.sector = 'private' AND first.latest_end < second.earliest_start
        WHEN 'private-to-public' THEN first.sector = 'private' AND second.sector = 'public' AND first.latest_end < second.earliest_start
        WHEN 'cabinet-to-lobbying' THEN first.cabinet AND second.lobbying AND first.latest_end < second.earliest_start
        WHEN 'collaboration-to-lobbying' THEN first.collaboration AND second.lobbying AND first.latest_end < second.earliest_start
    END AND (first.matches_filters OR second.matches_filters)
    ORDER BY first.observation_id, second.observation_id LIMIT 1;

    RETURN matched_positions;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.search_careers(mode text, name_terms text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date, after_id uuid, page_size integer)
RETURNS TABLE (person_id uuid, position_ids bigint[])
LANGUAGE plpgsql STABLE ROWS 1001 AS $$
DECLARE
    candidate_id uuid;
    found_count integer := 0;
    page_limit integer := greatest(0, least(coalesce(page_size, 50), 1001));
BEGIN
    IF mode IS NULL OR mode NOT IN ('mixed', 'public-to-private', 'private-to-public', 'institutional',
                                    'cabinet-to-lobbying', 'collaboration-to-lobbying') OR from_date > to_date OR page_limit = 0 THEN
        RETURN;
    END IF;

    FOR candidate_id IN
        WITH institutional_roles AS (
            SELECT role.person_id
            FROM read_model.career_fact AS role
            WHERE name_terms IS NULL AND mode = 'institutional' AND role.institutional
              AND (source_key IS NULL OR role.source = source_key)
              AND (role_kind IS NULL OR role.position_kind = role_kind)
              AND (sector_key IS NULL OR role.documented_sector = sector_key)
              AND (proof_kind IS NULL OR role.assertion_kind = proof_kind)
              AND (target_org IS NULL OR role.organization_id = target_org)
              AND (from_date IS NULL OR role.window_end >= from_date)
              AND (to_date IS NULL OR role.window_start <= to_date)
        ), seeds AS (
            SELECT role.person_id AS id FROM institutional_roles AS role
            GROUP BY role.person_id HAVING count(*) > 1
            UNION
            SELECT link.canonical_id FROM knowledge.assemblee_identity_link AS link
            JOIN institutional_roles AS role ON role.person_id IN (link.canonical_id, link.alias_id)
            GROUP BY link.canonical_id HAVING count(*) > 1
            UNION
            SELECT coalesce(resolved.entity_id, role.person_id)
            FROM read_model.career_fact AS role
            LEFT JOIN LATERAL read_model.resolve_graph_node(
                CASE WHEN role.source = 'documented-transitions' THEN role.person_id END
            ) AS resolved ON true
            WHERE name_terms IS NULL
              AND ((mode IN ('mixed', 'public-to-private', 'private-to-public') AND role.documented_sector = 'private')
                   OR (mode IN ('cabinet-to-lobbying', 'collaboration-to-lobbying') AND role.lobbying AND role.earliest_start IS NOT NULL))
            UNION
            SELECT link.canonical_id
            FROM knowledge.lobbying_documented_identity_link AS link
            WHERE name_terms IS NULL AND mode = 'cabinet-to-lobbying'
              AND link.cabinet_decision_observation_id IS NOT NULL
            UNION
            SELECT role.person_id
            FROM read_model.bodacc_mandate AS mandate
            JOIN read_model.career_fact AS role ON role.observation_id = mandate.position_observation_id
            WHERE name_terms IS NULL AND mode IN ('mixed', 'public-to-private', 'private-to-public') AND role.bodacc_candidate
            UNION
            SELECT resolved.entity_id
            FROM read_model.projected_identity AS name
            CROSS JOIN LATERAL read_model.resolve_graph_node(name.entity_id) AS resolved
            WHERE name_terms IS NOT NULL AND name.kind = 'person' AND read_model.career_identity_is_current(name.entity_id)
              AND to_tsvector('simple'::regconfig, name.normalized_name) @@ to_tsquery('simple'::regconfig, name_terms)
        )
        SELECT seed.id FROM seeds AS seed
        WHERE after_id IS NULL OR seed.id > after_id
        ORDER BY seed.id
    LOOP
        position_ids := read_model.career_pair(candidate_id, mode, source_key, role_kind, sector_key,
            proof_kind, target_org, from_date, to_date);
        IF position_ids IS NOT NULL THEN
            person_id := candidate_id;
            RETURN NEXT;
            found_count := found_count + 1;
            EXIT WHEN found_count >= page_limit;
        END IF;
    END LOOP;
END;
$$;
