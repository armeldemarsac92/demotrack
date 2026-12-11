-- Apply the local eligibility constraints inside the indexed scan, before the
-- representative can occupy a candidate slot. Generic callers keep their original contract.
CREATE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text,
    candidate_limit integer, nominal_source text, nominal_subject uuid, nominal_observed_on date)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE plpgsql STABLE AS $$
DECLARE
    block record;
    hit record;
    cursor_representative text;
    seen text[] := '{}';
BEGIN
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
                  = (scope, target, block.kind, block.value)
              AND evidence.representative > cursor_representative
              AND (nominal_observed_on IS NULL OR EXISTS (
                  SELECT FROM read_model.nominal_decision AS decision
                  WHERE decision.observation_id = evidence.observation_id
                    AND decision.decision_kind = 'nomination'
                    AND decision.source <> nominal_source AND decision.subject_id <> nominal_subject
                    AND decision.published_on <= nominal_observed_on
                    AND (block.kind <> 'appointment-day' OR EXISTS (
                        SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id
                    ))
                  OFFSET 0
              ))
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
                       evidence.representative) = (scope, target, requested.kind, requested.value, hit.representative)
            );
            RETURN NEXT;

            seen := array_append(seen, hit.representative);
            EXIT search_blocks WHEN cardinality(seen) = candidate_limit;
        END LOOP;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text DEFAULT NULL)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE AS $$
    SELECT * FROM knowledge.reconciliation_candidates(scope, target, blocks, excluded_representative,
        21, NULL, NULL, NULL);
$$;

CREATE OR REPLACE FUNCTION knowledge.stage_nominal_candidate_evidence(candidate_budget integer)
RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE
    use_shared_appointments boolean :=
        current_setting('demotrack.qualification_appointment_index', true) IS NOT DISTINCT FROM 'on';
    probe_limit integer := candidate_budget + 1;
    new_deferrals bigint;
BEGIN
    -- Sample only the decision keys before reading documentary text. Within
    -- each lookup, one extra decision proves overflow. Deduplicate decisions
    -- across paths so citing the same act and its article does not use twice
    -- the budget.
    CREATE TEMP TABLE nominal_candidate_evidence ON COMMIT DROP AS
    WITH inputs AS MATERIALIZED (
        SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, claim.source, NULL::date AS starts_on
        FROM pg_temp.nominal_affected_claimant AS affected
        JOIN knowledge.identity_reference_claim AS claim ON claim.claimant_id = affected.id
        WHERE claim.rule_version = 2
        UNION
        SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, claim.source, claim.starts_on
        FROM pg_temp.nominal_affected_claimant AS affected
        JOIN knowledge.dated_appointment_claim AS claim ON claim.claimant_id = affected.id
    ), claims AS MATERIALIZED (
        SELECT input.*, assignment.observed_on, assignment.effective_to
        FROM inputs AS input
        CROSS JOIN LATERAL (
            SELECT position.observed_on, position.effective_to FROM read_model.position AS position
            WHERE position.observation_id = input.observation_id AND position.person_id = input.claimant_id
            LIMIT 1
        ) AS assignment
        JOIN LATERAL (
            SELECT 1
            FROM read_model.position_documentary_names AS names
            WHERE names.observation_id = input.observation_id
              AND names.person_name IS NOT NULL AND names.organization_name IS NOT NULL
            OFFSET 0
        ) AS names ON true
    ), appointment_claims AS (
        SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, claim.source, claim.observed_on,
               max(claim.starts_on) AS starts_on, bool_or(claim.starts_on IS NULL) AS has_citations
        FROM claims AS claim
        WHERE use_shared_appointments
        GROUP BY claim.claimant_id, claim.observation_id, claim.normalized_name, claim.source, claim.observed_on
    )
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id,
           reference.reference_id AS citation, false AS dated, false AS index_exhausted
    FROM claims AS claim
    JOIN knowledge.identity_reference_claim AS reference
      ON (reference.observation_id, reference.rule_version) = (claim.observation_id, 2)
    CROSS JOIN LATERAL (
        WITH cited AS MATERIALIZED (
            SELECT match.observation_id
            FROM read_model.nominal_decisions_by_reference(reference.reference_id, claim.normalized_name) AS match
            WHERE NOT use_shared_appointments OR EXISTS (
                SELECT FROM ingestion.nominal_decision_observation AS detail
                WHERE detail.observation_id = match.observation_id AND detail.decision_kind = 'fin_fonctions'
            )
        )
        SELECT decision.observation_id AS decision_id
        FROM cited
        CROSS JOIN LATERAL (
            SELECT decision.observation_id
            FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = cited.observation_id
              AND decision.source <> claim.source AND decision.subject_id <> claim.claimant_id
              AND decision.decision_kind IN ('nomination', 'fin_fonctions')
              AND decision.published_on <= claim.observed_on
            OFFSET 0
        ) AS decision
        LIMIT probe_limit
    ) AS chosen
    WHERE claim.starts_on IS NULL
    UNION ALL
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id, '', false, false
    FROM claims AS claim
    CROSS JOIN LATERAL (
        SELECT decision.observation_id AS decision_id
        FROM read_model.nominal_decision AS decision
        WHERE decision.normalized_name = claim.normalized_name AND decision.source <> claim.source
          AND decision.subject_id <> claim.claimant_id AND decision.decision_kind = 'fin_fonctions'
          AND decision.published_on <= claim.observed_on AND decision.effective_on <= claim.observed_on
        LIMIT probe_limit
    ) AS chosen
    WHERE claim.starts_on IS NULL
    UNION ALL
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id, '', true, false
    FROM claims AS claim
    CROSS JOIN LATERAL (
        SELECT decision.observation_id AS decision_id
        FROM read_model.nominal_decision AS decision
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE decision.normalized_name = claim.normalized_name AND decision.source <> claim.source
          AND decision.subject_id <> claim.claimant_id AND decision.published_on <= claim.observed_on
          AND (
              (NOT use_shared_appointments AND decision.decision_kind = 'nomination' AND (decision.effective_on = claim.starts_on
                  OR (detail.government_act_silent AND decision.signed_on = claim.starts_on)))
              OR (decision.decision_kind = 'fin_fonctions' AND decision.effective_on >= claim.starts_on
                  AND decision.effective_on < claim.effective_to)
          )
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
        LIMIT probe_limit
    ) AS chosen
    WHERE claim.starts_on IS NOT NULL
    UNION ALL
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id,
           chosen.citation, chosen.dated, chosen.exhausted
    FROM appointment_claims AS claim
    CROSS JOIN LATERAL (
        SELECT ARRAY(
            SELECT reference.reference_id
            FROM knowledge.identity_reference_claim AS reference
            WHERE (reference.observation_id, reference.rule_version) = (claim.observation_id, 2)
              AND claim.has_citations
            ORDER BY reference.reference_id
        ) AS ids
    ) AS citations
    CROSS JOIN LATERAL (
        WITH blocks AS (
                SELECT 'official-reference' AS kind, jsonb_build_array(claim.normalized_name, key.value)::text AS value, 1 AS priority
                FROM unnest(citations.ids) AS reference(id)
                CROSS JOIN LATERAL (
                    VALUES (reference.id),
                        (CASE WHEN split_part(reference.id, '#', 2) <> ''
                              THEN split_part(reference.id, '#', 1) || '#' || split_part(reference.id, '#', 2) END)
                ) AS key(value)
                WHERE key.value IS NOT NULL
                UNION ALL
                SELECT 'appointment-day', jsonb_build_array(claim.normalized_name, to_char(claim.starts_on, 'YYYY-MM-DD'))::text, 2
                WHERE claim.starts_on IS NOT NULL
            ), hits AS MATERIALIZED (
                SELECT candidate.observation_id
                FROM knowledge.reconciliation_candidates('public', 'appointment', ARRAY(
                    SELECT ROW(block.kind, block.value)::knowledge.reconciliation_block_key
                    FROM blocks AS block ORDER BY block.priority, block.value COLLATE "C"
                ), NULL, 21, claim.source, claim.claimant_id, claim.observed_on) AS candidate
            ), bounded AS (
                SELECT hit.observation_id, count(*) OVER () > 20 AS exhausted FROM hits AS hit
            )
            SELECT hit.observation_id, coalesce(proof.citation, ''), coalesce(proof.dated, false), hit.exhausted
            FROM bounded AS hit
            LEFT JOIN LATERAL (
                SELECT match.citation, match.dated
                FROM read_model.projected_nominal_decision AS decision
                JOIN ingestion.nominal_decision_observation AS detail USING (observation_id)
                CROSS JOIN LATERAL (
                    SELECT reference.id AS citation, false AS dated
                    FROM unnest(citations.ids) AS reference(id)
                    WHERE decision.text_id = reference.id OR decision.article_id = reference.id
                       OR (decision.text_id = split_part(reference.id, '#', 1)
                           AND decision.article_id = split_part(reference.id, '#', 2) AND decision.article_id <> '')
                    UNION ALL
                    SELECT '', true
                    WHERE (detail.effective_on = claim.starts_on
                           OR (detail.government_act_silent AND detail.signed_on = claim.starts_on))
                      AND EXISTS (SELECT FROM ingestion.public_observation AS visible WHERE visible.id = decision.observation_id)
                ) AS match
                WHERE NOT hit.exhausted AND decision.observation_id = hit.observation_id
                OFFSET 0
            ) AS proof ON true
            WHERE hit.exhausted OR proof.dated IS NOT NULL
    ) AS chosen(decision_id, citation, dated, exhausted);

    CREATE TEMP TABLE nominal_candidate_overflow ON COMMIT DROP AS
    SELECT claimant_id, observation_id, normalized_name, bool_or(index_exhausted) AS index_exhausted
    FROM pg_temp.nominal_candidate_evidence
    GROUP BY claimant_id, observation_id, normalized_name
    HAVING count(DISTINCT decision_id) > candidate_budget OR bool_or(index_exhausted);

    -- Removing an overflowing claim would otherwise leave its competitors
    -- free to win by omission, including a claim under another spelling.
    CREATE TEMP TABLE nominal_candidate_blocked ON COMMIT DROP AS
    WITH RECURSIVE claims AS MATERIALIZED (
        SELECT DISTINCT claimant_id, observation_id, normalized_name FROM pg_temp.nominal_candidate_evidence
    ), blocked(claimant_id, normalized_name, blocking_budget) AS (
        SELECT claimant_id, normalized_name, CASE WHEN index_exhausted THEN 20 ELSE candidate_budget END
        FROM pg_temp.nominal_candidate_overflow
        UNION
        SELECT peer.claimant_id, peer.normalized_name, blocked.blocking_budget
        FROM blocked
        JOIN claims AS peer ON peer.claimant_id = blocked.claimant_id OR peer.normalized_name = blocked.normalized_name
    )
    SELECT claim.*, CASE WHEN EXISTS (
               SELECT FROM pg_temp.nominal_candidate_overflow AS overflow WHERE overflow.observation_id = claim.observation_id
           ) THEN 'candidate_budget' ELSE 'competing_candidate_budget' END AS reason, affected.blocking_budget
    FROM claims AS claim
    JOIN (
        SELECT claimant_id, normalized_name, min(blocking_budget) AS blocking_budget
        FROM blocked GROUP BY claimant_id, normalized_name
    ) AS affected USING (claimant_id, normalized_name);

    UPDATE knowledge.identity_resolution_deferral AS deferred
    SET closed_at = clock_timestamp()
    WHERE (deferred.method, deferred.rule_version) = ('nominal_document', 2)
      AND deferred.reason IN ('candidate_budget', 'competing_candidate_budget')
      AND deferred.closed_at IS NULL
      AND deferred.claimant_id IN (SELECT id FROM pg_temp.nominal_affected_claimant)
      AND NOT EXISTS (
          SELECT FROM pg_temp.nominal_candidate_blocked AS blocked
          WHERE (blocked.observation_id, blocked.reason) = (deferred.claim_observation_id, deferred.reason)
      );

    UPDATE knowledge.identity_resolution_deferral AS deferred
    SET candidate_budget = blocked.blocking_budget
    FROM pg_temp.nominal_candidate_blocked AS blocked
    WHERE (deferred.method, deferred.rule_version) = ('nominal_document', 2)
      AND deferred.closed_at IS NULL
      AND (deferred.claim_observation_id, deferred.reason) = (blocked.observation_id, blocked.reason)
      AND deferred.candidate_budget IS DISTINCT FROM blocked.blocking_budget;

    INSERT INTO knowledge.identity_resolution_deferral (
        claimant_id, claim_observation_id, normalized_name, method, rule_version, reason, candidate_budget
    )
    SELECT blocked.claimant_id, blocked.observation_id, blocked.normalized_name, 'nominal_document', 2,
           blocked.reason, blocked.blocking_budget
    FROM pg_temp.nominal_candidate_blocked AS blocked
    ON CONFLICT (claim_observation_id, method, rule_version, reason) WHERE closed_at IS NULL DO NOTHING;
    GET DIAGNOSTICS new_deferrals = ROW_COUNT;
    RETURN new_deferrals;
END;
$$;

DROP FUNCTION knowledge.reconciliation_dated_appointments(text, date, text, uuid, date);
