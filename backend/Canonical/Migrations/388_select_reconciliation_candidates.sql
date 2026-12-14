-- Reuse the block index on databases which already project documentary decisions.
DO $$
BEGIN
    IF to_regclass('knowledge.reconciliation_candidate_evidence') IS NULL THEN
        CREATE TABLE knowledge.reconciliation_candidate_evidence (
            visibility_scope text NOT NULL CHECK (visibility_scope <> ''),
            target_kind text NOT NULL CHECK (target_kind <> ''),
            block_kind text NOT NULL CHECK (block_kind <> ''),
            block_value text NOT NULL CHECK (block_value <> ''),
            representative text COLLATE "C" NOT NULL CHECK (representative <> ''),
            observation_id bigint NOT NULL REFERENCES ingestion.observation (id) ON DELETE CASCADE,
            PRIMARY KEY (visibility_scope, target_kind, block_kind, block_value, representative, observation_id)
        );

        CREATE INDEX reconciliation_candidate_observation_idx
            ON knowledge.reconciliation_candidate_evidence (observation_id);

        CREATE TYPE knowledge.reconciliation_block_key AS (kind text, value text);
    END IF;
END;
$$;

-- An untyped registration number, a declaration or the prefix of a SIRET is not an attestation.
ALTER TABLE ingestion.organization_observation ADD COLUMN siren_evidence text
    CHECK (siren_evidence IS NULL OR (
        siren_evidence IN ('Register', 'Attestation') AND organization_kind = 'legal_unit'
        AND invalid_siret IS NOT TRUE AND cardinality(registry_identifiers) = 1
        AND registry_identifiers[1] IS NOT NULL AND registry_identifiers[1] ~ '^siren:[0-9]{9}$'
    ));

-- Keep the name and date predicates of existing decisions on the indexed path.
-- A withdrawal can affect a whole publication or either end of a position.
CREATE FUNCTION knowledge.candidate_is_current(target text, proof_id bigint, block text,
    nominal_source text DEFAULT NULL, nominal_subject uuid DEFAULT NULL, nominal_date date DEFAULT NULL)
RETURNS boolean LANGUAGE plpgsql STABLE AS $$
DECLARE
    edition record;
BEGIN
    IF target = 'appointment' AND nominal_date IS NOT NULL THEN
        RETURN EXISTS (
            SELECT FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = proof_id AND decision.decision_kind = 'nomination'
              AND decision.source <> nominal_source AND decision.subject_id <> nominal_subject
              AND decision.published_on <= nominal_date AND (block <> 'appointment-day' OR EXISTS (
                  SELECT FROM ingestion.public_observation AS proof WHERE proof.id = proof_id
              ))
        );
    END IF;
    IF target NOT IN ('organization', 'person', 'concept', 'episode') THEN
        RETURN true;
    END IF;
    SELECT batch.source, batch.publication_scope, batch.revision INTO edition
    FROM ingestion.public_observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.id = proof_id;
    IF NOT FOUND THEN
        RETURN false;
    ELSIF edition.publication_scope = '' THEN
        IF NOT EXISTS (SELECT FROM knowledge.source_projection AS projection
                       WHERE (projection.source, projection.revision) = (edition.source, edition.revision)) THEN
            RETURN false;
        END IF;
    ELSIF NOT EXISTS (
        SELECT FROM knowledge.published_revision AS published
        WHERE (published.source, published.scope, published.revision) =
              (edition.source, edition.publication_scope, edition.revision) AND published.visible
    ) THEN
        RETURN false;
    END IF;
    IF target = 'organization' THEN
        RETURN EXISTS (SELECT FROM read_model.identity AS identity WHERE identity.observation_id = proof_id);
    END IF;
    RETURN EXISTS (
        SELECT FROM knowledge.position AS endpoints
        CROSS JOIN LATERAL (
            SELECT FROM read_model.position AS position
            WHERE (position.observation_id, position.person_id, position.organization_id) =
                  (endpoints.observation_id, endpoints.person_id, endpoints.organization_id)
            LIMIT 1
        ) AS active
        WHERE endpoints.observation_id = proof_id
    );
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text,
    candidate_limit integer, nominal_source text, nominal_subject uuid, nominal_observed_on date)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE plpgsql STABLE ROWS 21 AS $$
DECLARE
    block record;
    hit record;
    cursor_representative text;
    seen text[] := '{}';
BEGIN
    -- The representative is collated "C". Do not propagate it to the leading
    -- scope and target columns of the index through the function arguments.
    <<search_blocks>>
    FOR block IN
        SELECT kind, value FROM unnest(blocks) WITH ORDINALITY AS requested(kind, value, priority)
        GROUP BY kind, value ORDER BY min(priority)
    LOOP
        cursor_representative := '';
        LOOP
            SELECT evidence.representative, evidence.observation_id INTO hit
            FROM knowledge.reconciliation_candidate_evidence AS evidence
            WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value)
                  = (scope COLLATE "default", target COLLATE "default", block.kind, block.value)
              AND evidence.representative > cursor_representative
              AND knowledge.candidate_is_current(target, evidence.observation_id, block.kind,
                                                 nominal_source, nominal_subject, nominal_observed_on)
            ORDER BY evidence.representative, evidence.observation_id
            LIMIT 1;
            EXIT WHEN NOT FOUND;

            -- Seek past this representative's other attestations in the same block.
            cursor_representative := hit.representative;
            CONTINUE WHEN hit.representative IS NOT DISTINCT FROM excluded_representative
                          OR hit.representative = ANY(seen);

            representative := hit.representative;
            observation_id := hit.observation_id;
            SELECT array_agg(DISTINCT requested.kind ORDER BY requested.kind) INTO matching_block_kinds
            FROM unnest(blocks) AS requested(kind, value)
            WHERE requested.kind = block.kind OR EXISTS (
                SELECT FROM knowledge.reconciliation_candidate_evidence AS evidence
                WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value,
                       evidence.representative) = (scope COLLATE "default", target COLLATE "default",
                                                   requested.kind, requested.value, hit.representative)
                  AND knowledge.candidate_is_current(target, evidence.observation_id, requested.kind,
                                                     nominal_source, nominal_subject, nominal_observed_on)
            );
            RETURN NEXT;

            seen := array_append(seen, hit.representative);
            EXIT search_blocks WHEN cardinality(seen) >= least(candidate_limit, 21);
        END LOOP;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text DEFAULT NULL)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE ROWS 21 AS $$
    SELECT * FROM knowledge.reconciliation_candidates(scope, target, blocks, excluded_representative,
        21, NULL, NULL, NULL);
$$;

-- Each searchable observation also carries its own restart keys, even when it has no peer.
-- New and superseded keys move with the normal projection, in the receipt transaction.
CREATE FUNCTION knowledge.index_candidates(import_id uuid) RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', 'organization', block.kind, block.value,
           CASE WHEN block.kind = 'register' THEN identity.entity_id::text
                ELSE coalesce(verified.siren, identity.entity_id::text) END, org.observation_id
    FROM ingestion.organization_observation AS org
    JOIN read_model.projected_identity AS identity USING (observation_id)
    JOIN ingestion.observation AS observed ON observed.id = org.observation_id
    CROSS JOIN LATERAL (
        SELECT CASE WHEN org.siren_evidence IS NOT NULL AND observed.assertion_kind = 'official_record'
                    THEN org.registry_identifiers[1] END AS siren
    ) AS verified
    CROSS JOIN LATERAL (
        SELECT 'register', verified.siren WHERE verified.siren IS NOT NULL AND org.siren_evidence = 'Register'
        UNION ALL
        SELECT 'attested', verified.siren WHERE verified.siren IS NOT NULL
        UNION ALL
        SELECT 'name-kind', jsonb_build_array(org.display_name, org.organization_kind)::text
        UNION ALL
        SELECT 'name-kind', jsonb_build_array(former, org.organization_kind)::text
        FROM unnest(org.former_names) AS former
        WHERE verified.siren IS NOT NULL AND org.siren_evidence = 'Register' AND btrim(former) <> ''
        UNION ALL
        SELECT 'name-sector', jsonb_build_array(org.normalized_name, org.sector)::text
        WHERE org.normalized_name <> '' AND org.sector NOT IN ('', 'unknown')
    ) AS block(kind, value)
    WHERE org.batch_id = import_id
    ON CONFLICT DO NOTHING;

    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', entry.target, entry.kind, entry.value, entry.member, role.observation_id
    FROM ingestion.position_observation AS role
    JOIN read_model.projected_position AS position USING (observation_id)
    JOIN read_model.projected_identity AS holder ON holder.entity_id = position.person_id
    JOIN ingestion.observation AS observed ON observed.id = role.observation_id
    JOIN read_model.projected_identity AS employer ON employer.entity_id = position.organization_id
    LEFT JOIN knowledge.reconciliation_candidate_evidence AS attested
      ON (attested.observation_id, attested.visibility_scope, attested.target_kind, attested.block_kind) =
         (employer.observation_id, 'public', 'organization', 'attested')
    CROSS JOIN LATERAL (
        VALUES ('concept', 'function', role.position_kind, jsonb_build_array(role.position_kind, role.title)::text),
               ('person', 'holder-organization',
                jsonb_build_array(holder.normalized_name, coalesce(attested.representative, employer.entity_id::text))::text,
                position.person_id::text),
               ('episode', 'holder-day', CASE WHEN role.effective_from IS NOT NULL
                    THEN jsonb_build_array(holder.normalized_name, role.effective_from)::text END, role.observation_id::text)
        UNION ALL
        SELECT 'episode', 'holder-reference', jsonb_build_array(holder.normalized_name, reference)::text, role.observation_id::text
        FROM unnest(observed.document_references) AS reference WHERE btrim(reference) <> ''
    ) AS entry(target, kind, value, member)
    WHERE role.batch_id = import_id AND role.temporal_status <> 'planned'
      AND entry.value IS NOT NULL AND entry.value <> '' AND holder.normalized_name <> ''
    ON CONFLICT DO NOTHING;
$$;

-- These are potential comparisons, never identity or episode decisions. A unique
-- official referent is returned separately, without forming a comparison pair.
CREATE FUNCTION knowledge.select_candidates(mention bigint, target text)
RETURNS TABLE (outcome text, representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE AS $$
    WITH search AS MATERIALIZED (
        SELECT min(entry.representative) FILTER (WHERE entry.block_kind <> 'register') AS member,
               bool_or(entry.block_kind = 'attested') AS official,
               min(entry.block_value::jsonb ->> 1) FILTER (WHERE entry.block_kind = 'holder-organization') AS employer,
               array_agg(ROW(entry.block_kind, entry.block_value)::knowledge.reconciliation_block_key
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

-- Receipts prevent an old edition from being delivered twice. Populate its keys
-- without replaying delivery, rewriting a projection or admitting a private scope.
SELECT knowledge.index_candidates(batch.id)
FROM knowledge.published_revision AS published
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                                (published.source, published.scope, published.revision)
WHERE published.visible;
