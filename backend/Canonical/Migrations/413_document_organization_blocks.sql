CREATE OR REPLACE FUNCTION knowledge.document_candidates(terms jsonb, document_keys text[])
RETURNS jsonb LANGUAGE sql STABLE AS $$
    WITH mentions AS MATERIALIZED (
        SELECT * FROM jsonb_to_recordset(terms) AS m(i integer, holder text, organization text, label text, role text, started date)
    ), organizations AS MATERIALIZED (
        -- One search per spelling. All occurrences keep their own ordinal.
        SELECT unnest(m.ordinals) AS i, hit.*
        FROM (SELECT organization, label, array_agg(i) AS ordinals FROM mentions
              WHERE organization IS NOT NULL GROUP BY organization, label) AS m
        CROSS JOIN LATERAL knowledge.select_candidate_blocks('organization', ARRAY(
            WITH names AS (
                SELECT o.display_name AS label, o.organization_kind, p.observation_id
                FROM read_model.projected_identity AS p
                JOIN ingestion.organization_observation AS o USING (observation_id)
                WHERE p.kind = 'organization' AND p.normalized_name = m.organization
                UNION ALL
                SELECT m.label, registered.organization_kind, entry.observation_id
                FROM knowledge.reconciliation_candidate_evidence AS entry
                JOIN ingestion.organization_observation AS registered USING (observation_id)
                WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'organization', 'register')
                  AND m.label = ANY(registered.former_names)
            )
            SELECT ROW('name-kind', jsonb_build_array(label, organization_kind)::text)::knowledge.reconciliation_block_key
            FROM names GROUP BY label, organization_kind
            HAVING EXISTS (
                SELECT FROM unnest(array_agg(observation_id)) AS evidence(id)
                WHERE knowledge.candidate_is_current('organization', evidence.id, NULL))
            LIMIT 33)) AS hit
    ), contexts AS MATERIALIZED (
        -- Reuse the institution already indexed for this endpoint (including official aliases).
        SELECT o.i, coalesce((
            SELECT entry.block_value::jsonb ->> 1 FROM read_model.projected_position AS p
            JOIN knowledge.reconciliation_candidate_evidence AS entry USING (observation_id)
            WHERE p.organization_id = org.entity_id AND (entry.visibility_scope, entry.target_kind, entry.block_kind)
                = ('public', 'person', 'holder-organization')
            LIMIT 1), o.representative) AS institution
        FROM organizations AS o JOIN read_model.projected_identity AS org USING (observation_id)
        WHERE o.outcome = 'candidate'
    ), searches AS (
        SELECT m.i, 'person' AS target, ARRAY(
            SELECT ROW('holder-organization', jsonb_build_array(m.holder, c.institution)::text)::knowledge.reconciliation_block_key
            FROM contexts AS c WHERE c.i = m.i
            UNION
            SELECT ROW(CASE WHEN m.holder LIKE '_ %' THEN 'holder-full' ELSE 'holder-initial' END,
                       jsonb_build_array(left(m.holder, 1), c.institution, split_part(m.holder, ' ', 2))::text)::knowledge.reconciliation_block_key
            FROM contexts AS c WHERE c.i = m.i AND m.holder LIKE '% %' AND m.holder NOT LIKE '% % %'
            LIMIT 33
        ) AS blocks
        FROM mentions AS m WHERE m.holder IS NOT NULL
        UNION ALL
        SELECT m.i, 'episode', ARRAY(
            SELECT ROW('holder-reference', jsonb_build_array(m.holder, reference)::text)::knowledge.reconciliation_block_key
            FROM unnest(document_keys) AS reference
            UNION ALL
            SELECT ROW('holder-day', jsonb_build_array(m.holder, m.started)::text)::knowledge.reconciliation_block_key
            WHERE m.started IS NOT NULL
            LIMIT 33)
        FROM mentions AS m WHERE m.holder IS NOT NULL
    ), concepts AS MATERIALIZED (
        SELECT m.role, hit.*
        FROM (SELECT DISTINCT role FROM mentions WHERE role IS NOT NULL) AS m
        CROSS JOIN LATERAL knowledge.select_candidate_blocks('concept', ARRAY(
            SELECT ROW('function', p.position_kind)::knowledge.reconciliation_block_key
            FROM (SELECT DISTINCT position_kind FROM ingestion.position_observation WHERE title = m.role) AS p
            WHERE EXISTS (
                SELECT FROM knowledge.reconciliation_candidate_evidence AS e
                WHERE (e.visibility_scope, e.target_kind, e.block_kind, e.block_value, e.representative) =
                    ('public', 'concept', 'function', p.position_kind, jsonb_build_array(p.position_kind, m.role)::text)
                  AND knowledge.candidate_is_current('concept', e.observation_id, NULL))
            LIMIT 33)) AS hit
    ), results AS (
        SELECT i, 'organization' AS target, outcome, observation_id, matching_block_kinds FROM organizations
        UNION ALL
        SELECT s.i, s.target, hit.outcome, hit.observation_id, hit.matching_block_kinds
        FROM searches AS s
        CROSS JOIN LATERAL knowledge.select_candidate_blocks(s.target, s.blocks) AS hit
        UNION ALL
        SELECT m.i, 'concept', c.outcome, c.observation_id, c.matching_block_kinds
        FROM mentions AS m JOIN concepts AS c USING (role)
    )
    SELECT coalesce(jsonb_agg(r ORDER BY r.i, r.target, r.observation_id), '[]'::jsonb) FROM results AS r;
$$;
