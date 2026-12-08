CREATE FUNCTION read_model.career_fact_proof_is_current(fact read_model.career_fact, anchor_id uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.career_edition_is_current((fact).source, (fact).revision)
       AND read_model.career_position_is_public((fact).observation_id)
       AND CASE WHEN (fact).source IN ('documented-transitions', 'lobbying')
           THEN NOT read_model.is_redundant_documented_position(anchor_id, (fact).person_id, (fact).observation_id)
           ELSE true END;
$$;

CREATE OR REPLACE FUNCTION read_model.career_pair(anchor_id uuid, mode text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date)
RETURNS bigint[] LANGUAGE plpgsql STABLE AS $$
DECLARE
    members uuid[];
    matched_positions bigint[];
    first_position read_model.career_fact;
    candidate read_model.career_fact;
    later_positions bigint[] := ARRAY[]::bigint[];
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

    IF mode = 'institutional' THEN
        -- Both positions must match the search. Check their proofs as they are read in observation order.
        FOR candidate IN
            SELECT fact.*
            FROM read_model.career_fact AS fact
            LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
                AS verified ON true
            WHERE fact.person_id = ANY(members) AND fact.institutional
              AND (source_key IS NULL OR fact.source = source_key)
              AND (role_kind IS NULL OR fact.position_kind = role_kind)
              AND (sector_key IS NULL OR sector_key = CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector
                    THEN 'private' ELSE fact.documented_sector END)
              AND (proof_kind IS NULL OR fact.assertion_kind = proof_kind)
              AND (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                   SELECT FROM read_model.legal_unit AS unit
                   WHERE unit.siren = verified.siren AND unit.entity_id = target_org
              ))
              AND (from_date IS NULL OR fact.window_end >= from_date)
              AND (to_date IS NULL OR fact.window_start <= to_date)
            ORDER BY fact.observation_id
        LOOP
            CONTINUE WHEN read_model.career_fact_proof_is_current(candidate, anchor_id) IS NOT TRUE;

            IF first_position.observation_id IS NULL THEN
                first_position := candidate;
            ELSIF (first_position.position_key <> candidate.position_key OR first_position.institution_key <> candidate.institution_key)
                  AND (first_position.institution_key, first_position.normalized_title) <>
                      (candidate.institution_key, candidate.normalized_title) THEN
                RETURN ARRAY[first_position.observation_id, candidate.observation_id];
            ELSE
                later_positions := array_append(later_positions, candidate.observation_id);
            END IF;
        END LOOP;

        -- A later pair is possible when the first verified position has no compatible second.
        SELECT ARRAY[first.observation_id, second.observation_id] INTO matched_positions
        FROM read_model.career_fact AS first
        JOIN read_model.career_fact AS second ON second.observation_id > first.observation_id
        WHERE first.observation_id = ANY(later_positions) AND second.observation_id = ANY(later_positions)
          AND (first.position_key <> second.position_key OR first.institution_key <> second.institution_key)
          AND (first.institution_key, first.normalized_title) <> (second.institution_key, second.normalized_title)
        ORDER BY first.observation_id, second.observation_id LIMIT 1;

        RETURN matched_positions;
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
        LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
            AS verified ON true
        WHERE fact.person_id = ANY(members)
          AND read_model.career_fact_proof_is_current(fact, anchor_id)
          AND CASE mode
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
