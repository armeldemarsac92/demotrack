CREATE OR REPLACE FUNCTION knowledge.stage_nominal_candidate_evidence(candidate_budget integer)
RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE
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
    ), candidate_inputs AS MATERIALIZED (
        -- Keep inputs that can match a cessation by name or an appointment
        -- by an exact indexed key, including every input for citation/date grouping.
        SELECT input.* FROM inputs AS input
        WHERE EXISTS (
            SELECT FROM read_model.projected_nominal_decision AS decision
            WHERE decision.normalized_name = input.normalized_name
        ) OR EXISTS (
            SELECT FROM knowledge.identity_reference_claim AS reference
            CROSS JOIN LATERAL (
                VALUES (reference.reference_id),
                    (CASE WHEN split_part(reference.reference_id, '#', 2) <> ''
                          THEN split_part(reference.reference_id, '#', 1) || '#' || split_part(reference.reference_id, '#', 2) END)
            ) AS key(value)
            WHERE (reference.observation_id, reference.rule_version) = (input.observation_id, 2)
              AND key.value IS NOT NULL
              AND EXISTS (
                  SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                  WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                      = ('public', 'appointment', 'official-reference', jsonb_build_array(input.normalized_name, key.value)::text)
                  OFFSET 0
              )
        ) OR EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS dated
            WHERE dated.observation_id = input.observation_id
              AND EXISTS (
                  SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                  WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                      = ('public', 'appointment', 'appointment-day',
                         jsonb_build_array(input.normalized_name, to_char(dated.starts_on, 'YYYY-MM-DD'))::text)
                  OFFSET 0
              )
        )
    ), claims AS MATERIALIZED (
        SELECT input.*, assignment.observed_on, assignment.effective_to
        FROM candidate_inputs AS input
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
            WHERE EXISTS (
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
        WHERE decision.normalized_name = claim.normalized_name AND decision.source <> claim.source
          AND decision.subject_id <> claim.claimant_id AND decision.published_on <= claim.observed_on
          AND decision.decision_kind = 'fin_fonctions'
          AND decision.effective_on >= claim.starts_on AND decision.effective_on < claim.effective_to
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

-- Recheck existing dossiers that may now exceed the appointment budget.
WITH possible_overflows AS (
    SELECT decision.normalized_name
    FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.nominal_decision_observation AS detail USING (observation_id)
    WHERE detail.decision_kind = 'nomination'
    GROUP BY decision.normalized_name HAVING count(*) > 20
)
INSERT INTO knowledge.nominal_candidate_budget_recheck (claimant_id)
SELECT claimant_id FROM knowledge.identity_reference_claim JOIN possible_overflows USING (normalized_name)
WHERE rule_version = 2
UNION
SELECT claimant_id FROM knowledge.dated_appointment_claim JOIN possible_overflows USING (normalized_name)
ON CONFLICT DO NOTHING;
