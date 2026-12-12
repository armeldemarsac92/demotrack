CREATE OR REPLACE FUNCTION read_model.search_careers(mode text, name_terms text, source_key text, role_kind text,
    sector_key text, proof_kind text, target_org uuid, from_date date, to_date date, after_id uuid, page_size integer)
RETURNS TABLE(person_id uuid, position_ids bigint[]) LANGUAGE plpgsql STABLE ROWS 1001 AS $$
DECLARE
    candidates refcursor;
    candidate_id uuid;
    target_organizations uuid[];
    found_count integer := 0;
    page_limit integer := greatest(0, least(coalesce(page_size, 50), 1001));
BEGIN
    IF mode IS NULL OR mode NOT IN ('mixed', 'public-to-private', 'private-to-public', 'institutional',
                                    'cabinet-to-lobbying', 'collaboration-to-lobbying') OR from_date > to_date OR page_limit = 0 THEN
        RETURN;
    END IF;

    -- Plan only the candidate query used for this search. All modes apply the same proof checks below.
    IF name_terms IS NOT NULL THEN
        OPEN candidates NO SCROLL FOR
            SELECT DISTINCT resolved.entity_id
            FROM read_model.projected_identity AS name
            CROSS JOIN LATERAL read_model.resolve_graph_node(name.entity_id) AS resolved
            WHERE name.kind = 'person' AND read_model.career_identity_is_current(name.entity_id)
              AND to_tsvector('simple'::regconfig, name.normalized_name) @@ to_tsquery('simple'::regconfig, name_terms)
              AND (after_id IS NULL OR resolved.entity_id > after_id)
            ORDER BY resolved.entity_id;
    ELSIF mode = 'institutional' THEN
        target_organizations := read_model.organization_filter_ids(target_org);
        OPEN candidates NO SCROLL FOR
            -- Count positions once per source identity before considering linked Assembly records.
            WITH institutional_roles AS MATERIALIZED (
                SELECT role.person_id, count(*) AS role_count
                FROM read_model.career_fact AS role
                WHERE role.institutional
                  AND (source_key IS NULL OR role.source = source_key)
                  AND (role_kind IS NULL OR role.position_kind = role_kind)
                  AND (sector_key IS NULL OR role.documented_sector = sector_key)
                  AND (proof_kind IS NULL OR role.assertion_kind = proof_kind)
                  AND (target_org IS NULL OR role.organization_id = ANY(target_organizations))
                  AND (from_date IS NULL OR role.window_end >= from_date)
                  AND (to_date IS NULL OR role.window_start <= to_date)
                GROUP BY role.person_id
            ), seeds AS (
                SELECT role.person_id AS id FROM institutional_roles AS role WHERE role.role_count > 1
                UNION
                SELECT link.canonical_id FROM knowledge.assemblee_confirmed_identity_pair AS link
                LEFT JOIN institutional_roles AS canonical ON canonical.person_id = link.canonical_id
                LEFT JOIN institutional_roles AS alias ON alias.person_id = link.alias_id AND link.alias_id <> link.canonical_id
                GROUP BY link.canonical_id
                HAVING sum(coalesce(canonical.role_count, 0) + coalesce(alias.role_count, 0)) > 1
            )
            SELECT seed.id FROM seeds AS seed
            WHERE after_id IS NULL OR seed.id > after_id
            ORDER BY seed.id;
    ELSE
        OPEN candidates NO SCROLL FOR
            WITH seeds AS (
                SELECT coalesce(resolved.entity_id, role.person_id) AS id
                FROM read_model.career_fact AS role
                LEFT JOIN LATERAL read_model.resolve_graph_node(
                    CASE WHEN role.source = 'documented-transitions' THEN role.person_id END
                ) AS resolved ON true
                WHERE (mode IN ('mixed', 'public-to-private', 'private-to-public') AND role.documented_sector = 'private')
                   OR (mode IN ('cabinet-to-lobbying', 'collaboration-to-lobbying') AND role.lobbying AND role.earliest_start IS NOT NULL)
                UNION
                SELECT link.canonical_id
                FROM knowledge.lobbying_confirmed_identity_pair AS link
                WHERE mode = 'cabinet-to-lobbying' AND link.cabinet_decision_observation_id IS NOT NULL
                UNION
                SELECT role.person_id
                FROM read_model.bodacc_mandate AS mandate
                JOIN read_model.career_fact AS role ON role.observation_id = mandate.position_observation_id
                WHERE mode IN ('mixed', 'public-to-private', 'private-to-public') AND role.bodacc_candidate
            )
            SELECT seed.id FROM seeds AS seed
            WHERE after_id IS NULL OR seed.id > after_id
            ORDER BY seed.id;
    END IF;

    LOOP
        FETCH candidates INTO candidate_id;
        EXIT WHEN NOT FOUND;

        position_ids := read_model.career_pair(candidate_id, mode, source_key, role_kind, sector_key,
            proof_kind, target_org, from_date, to_date);
        IF position_ids IS NOT NULL THEN
            person_id := candidate_id;
            RETURN NEXT;
            found_count := found_count + 1;
            EXIT WHEN found_count >= page_limit;
        END IF;
    END LOOP;
    CLOSE candidates;
END;
$$;
