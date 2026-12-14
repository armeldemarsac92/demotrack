-- The paid response is reusable, but its projection onto the current stock is per edition.
ALTER TABLE knowledge.document_analysis_binding ADD COLUMN reconciliation jsonb;

ALTER TABLE knowledge.document_analysis_attempt ADD COLUMN conversion_generation integer NOT NULL DEFAULT 0;

-- The shared row owns the conversion version, including for binaries predating this guard.
-- Reordering or losing any line invalidates the candidate ordinals of every edition.
CREATE FUNCTION knowledge.replace_document_conversion() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.conversion_generation < OLD.conversion_generation OR
       (OLD.anchored_facts IS NOT NULL AND NEW.conversion_generation = OLD.conversion_generation) THEN
        RETURN NULL;
    END IF;
    UPDATE knowledge.document_analysis_binding SET reconciliation = NULL
    WHERE attempt_id = NEW.id AND reconciliation IS NOT NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER replace_document_conversion BEFORE UPDATE OF anchored_facts, conversion_generation
    ON knowledge.document_analysis_attempt FOR EACH ROW
    WHEN (NEW.payload_redacted_at IS NULL AND (NEW.conversion_generation <> OLD.conversion_generation
          OR NEW.anchored_facts IS DISTINCT FROM OLD.anchored_facts))
    EXECUTE FUNCTION knowledge.replace_document_conversion();

CREATE FUNCTION knowledge.clear_document_reconciliation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.reconciliation := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_document_reconciliation BEFORE UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (NEW.withdrawn_at IS NOT NULL AND NEW.reconciliation IS NOT NULL)
    EXECUTE FUNCTION knowledge.clear_document_reconciliation();

CREATE VIEW knowledge.document_normalized_facts AS
SELECT d.id AS document_id, d.sha256, d.input_sha256, d.document_keys, b.request_key, a.id AS attempt_id,
       a.raw_attempt_id, a.anchored_facts AS facts
FROM ingestion.available_document_reading AS d
JOIN knowledge.document_analysis_binding AS b ON b.input_document_id = d.id
JOIN knowledge.document_analysis_attempt AS a ON a.id = b.attempt_id
JOIN knowledge.enrichment_request AS job ON (job.kind, job.request_key) =
    ('document-facts', substr(b.request_key, 9))
WHERE b.withdrawn_at IS NULL AND starts_with(b.request_key, 'reading:')
  AND job.documentary_generation = a.conversion_generation AND job.outcome = 'normalized'
  AND a.origin_kind = 'document-facts' AND a.contract_version = 'normalized-facts-v1'
  AND a.anchored_facts IS NOT NULL AND a.payload_redacted_at IS NULL
  AND EXISTS (SELECT FROM knowledge.document_raw_facts AS raw
      WHERE (raw.input_document_id, raw.id, raw.facts_sha256) = (d.id, a.raw_attempt_id, a.raw_facts_sha256));

-- One gate decides whether a block search is complete and sufficiently supported.
CREATE FUNCTION knowledge.select_candidate_blocks(target text, keys knowledge.reconciliation_block_key[],
    excluded text DEFAULT NULL, attested boolean DEFAULT false, institution text DEFAULT NULL)
RETURNS TABLE (outcome text, representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE ROWS 21 AS $$
    WITH search AS (
        SELECT keys AS blocks, excluded AS member, attested AS official, institution AS employer
    ), hits AS MATERIALIZED (
        SELECT hit.* FROM search
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', target,
            CASE WHEN search.official
                 THEN ARRAY[ROW('register', search.member)::knowledge.reconciliation_block_key]
                 WHEN cardinality(search.blocks) <= 32 THEN search.blocks END, search.member,
            CASE WHEN search.official THEN 2 ELSE 21 END, NULL, NULL, NULL) AS hit
    ), registrations AS (
        SELECT count(unit.representative) AS anchors FROM (
            SELECT candidate.representative AS key FROM hits AS candidate WHERE NOT (SELECT official FROM search)
            UNION SELECT employer FROM search
        ) AS identity
        LEFT JOIN LATERAL knowledge.reconciliation_candidates('public', 'organization',
            ARRAY[ROW('register', identity.key)::knowledge.reconciliation_block_key],
            NULL, 2, NULL, NULL, NULL) AS unit ON true
        WHERE starts_with(identity.key, 'siren:')
        GROUP BY identity.key
    ), result AS MATERIALIZED (
        SELECT CASE
            WHEN size = 0 THEN 'waiting'
            WHEN search.official THEN CASE WHEN size = 1 THEN 'official' ELSE 'conflict' END
            WHEN size > 20 THEN 'overflow'
            WHEN (SELECT max(anchors) FROM registrations) > 1 THEN 'conflict'
            WHEN (SELECT min(anchors) FROM registrations) = 0 THEN 'waiting'
            ELSE 'candidate' END AS status
        FROM search CROSS JOIN (SELECT count(*) AS size FROM hits) AS total
    )
    SELECT result.status, hit.representative, hit.observation_id, hit.matching_block_kinds
    FROM result LEFT JOIN hits AS hit ON result.status IN ('official', 'candidate')
    ORDER BY ('holder-reference' = ANY(hit.matching_block_kinds)) DESC,
             cardinality(hit.matching_block_kinds) DESC, hit.representative COLLATE "C";
$$;

CREATE OR REPLACE FUNCTION knowledge.select_candidates(mention bigint, target text)
RETURNS TABLE (outcome text, representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE AS $$
    WITH search AS MATERIALIZED (
        SELECT min(entry.representative) FILTER (WHERE entry.block_kind <> 'register') AS member,
               bool_or(entry.block_kind = 'attested') AS official,
               min(entry.block_value::jsonb ->> 1) FILTER (WHERE entry.block_kind = 'holder-organization') AS employer,
               -- Only a shortened given name may probe different full names.
               array_agg(ROW(CASE entry.block_kind WHEN 'holder-initial' THEN 'holder-full'
                                                   WHEN 'holder-full' THEN 'holder-initial'
                                                   ELSE entry.block_kind END, entry.block_value)::knowledge.reconciliation_block_key
                         ORDER BY (entry.block_kind = 'holder-reference') DESC, entry.block_kind, entry.block_value)
                   FILTER (WHERE entry.block_kind NOT IN ('attested', 'register')) AS blocks
        FROM (
            SELECT representative, block_kind, block_value FROM knowledge.reconciliation_candidate_evidence
            WHERE observation_id = mention AND visibility_scope = 'public' AND target_kind = target
              AND target IN ('organization', 'person', 'concept', 'episode')
              AND knowledge.candidate_is_current(target, mention, NULL)
            -- Exact attestations come first. Keep every restart key in the index,
            -- but never infer uniqueness from an incomplete search of a long citation list.
            ORDER BY block_kind COLLATE "C" LIMIT 33
        ) AS entry
        HAVING count(*) > 0
    )
    SELECT hit.* FROM search
    CROSS JOIN LATERAL knowledge.select_candidate_blocks(target, search.blocks, search.member, search.official, search.employer) AS hit;
$$;

CREATE INDEX document_role_title_idx ON ingestion.position_observation USING hash (title);

-- Search using the same public blocks. Free text supplies no register attestation or category.
CREATE FUNCTION knowledge.document_candidates(terms jsonb, document_keys text[])
RETURNS jsonb LANGUAGE sql STABLE AS $$
    WITH mentions AS MATERIALIZED (
        SELECT * FROM jsonb_to_recordset(terms) AS m(i integer, holder text, organization text, label text, role text, started date)
    ), organizations AS MATERIALIZED (
        SELECT m.i, hit.*
        FROM mentions AS m
        CROSS JOIN LATERAL knowledge.select_candidate_blocks('organization', ARRAY(
            WITH names AS MATERIALIZED (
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
            SELECT DISTINCT ROW('name-kind', jsonb_build_array(label, organization_kind)::text)::knowledge.reconciliation_block_key
            FROM names WHERE knowledge.candidate_is_current('organization', observation_id, NULL)
            LIMIT 33)) AS hit
        WHERE m.organization IS NOT NULL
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
