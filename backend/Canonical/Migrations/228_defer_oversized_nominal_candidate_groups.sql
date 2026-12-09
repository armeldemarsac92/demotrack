CREATE TABLE knowledge.identity_resolution_deferral (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    claim_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    normalized_name text NOT NULL,
    method text NOT NULL,
    rule_version integer NOT NULL CHECK (rule_version > 0),
    reason text NOT NULL,
    candidate_budget integer NOT NULL CHECK (candidate_budget > 0),
    deferred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    closed_at timestamptz
);

CREATE UNIQUE INDEX identity_resolution_open_deferral_idx
    ON knowledge.identity_resolution_deferral (claim_observation_id, method, rule_version, reason)
    WHERE closed_at IS NULL;

CREATE TABLE knowledge.nominal_candidate_budget_recheck (
    claimant_id uuid PRIMARY KEY REFERENCES knowledge.identity (id)
);

-- Only existing names with more decisions than the new budget can be affected.
WITH large_names AS (
    SELECT normalized_name FROM read_model.projected_nominal_decision GROUP BY normalized_name HAVING count(*) > 32
)
INSERT INTO knowledge.nominal_candidate_budget_recheck (claimant_id)
SELECT claimant_id FROM knowledge.identity_reference_claim JOIN large_names USING (normalized_name)
UNION
SELECT claimant_id FROM knowledge.dated_appointment_claim JOIN large_names USING (normalized_name);

CREATE FUNCTION knowledge.stage_nominal_candidate_evidence(candidate_budget integer)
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
    ), claims AS MATERIALIZED (
        SELECT input.*, assignment.observed_on, assignment.effective_to
        FROM inputs AS input
        CROSS JOIN LATERAL (
            SELECT position.observed_on, position.effective_to FROM read_model.position AS position
            WHERE position.observation_id = input.observation_id AND position.person_id = input.claimant_id
            LIMIT 1
        ) AS assignment
        JOIN read_model.position_documentary_names AS names ON names.observation_id = input.observation_id
        WHERE names.person_name IS NOT NULL AND names.organization_name IS NOT NULL
    )
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id,
           reference.reference_id AS citation, false AS dated
    FROM claims AS claim
    JOIN knowledge.identity_reference_claim AS reference
      ON (reference.observation_id, reference.rule_version) = (claim.observation_id, 2)
    CROSS JOIN LATERAL (
        SELECT decision.observation_id AS decision_id
        FROM (
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE text_id = reference.reference_id AND normalized_name = claim.normalized_name
            UNION ALL
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE article_id = reference.reference_id AND normalized_name = claim.normalized_name
            UNION ALL
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE text_id = split_part(reference.reference_id, '#', 1)
              AND article_id = split_part(reference.reference_id, '#', 2)
              AND article_id <> '' AND normalized_name = claim.normalized_name
        ) AS cited
        JOIN read_model.nominal_decision AS decision USING (observation_id)
        WHERE decision.source <> claim.source AND decision.subject_id <> claim.claimant_id
          AND decision.decision_kind IN ('nomination', 'fin_fonctions') AND decision.published_on <= claim.observed_on
        LIMIT probe_limit
    ) AS chosen
    WHERE claim.starts_on IS NULL
    UNION ALL
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id, '', false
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
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id, '', true
    FROM claims AS claim
    CROSS JOIN LATERAL (
        SELECT decision.observation_id AS decision_id
        FROM read_model.nominal_decision AS decision
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE decision.normalized_name = claim.normalized_name AND decision.source <> claim.source
          AND decision.subject_id <> claim.claimant_id AND decision.published_on <= claim.observed_on
          AND (
              (decision.decision_kind = 'nomination' AND (decision.effective_on = claim.starts_on
                  OR (detail.government_act_silent AND decision.signed_on = claim.starts_on)))
              OR (decision.decision_kind = 'fin_fonctions' AND decision.effective_on >= claim.starts_on
                  AND decision.effective_on < claim.effective_to)
          )
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
        LIMIT probe_limit
    ) AS chosen
    WHERE claim.starts_on IS NOT NULL;

    CREATE TEMP TABLE nominal_candidate_overflow ON COMMIT DROP AS
    SELECT claimant_id, observation_id, normalized_name FROM pg_temp.nominal_candidate_evidence
    GROUP BY claimant_id, observation_id, normalized_name
    HAVING count(DISTINCT decision_id) > candidate_budget;

    -- Removing an overflowing claim would otherwise leave its competitors
    -- free to win by omission, including a claim under another spelling.
    CREATE TEMP TABLE nominal_candidate_blocked ON COMMIT DROP AS
    WITH RECURSIVE claims AS MATERIALIZED (
        SELECT DISTINCT claimant_id, observation_id, normalized_name FROM pg_temp.nominal_candidate_evidence
    ), blocked(claimant_id, normalized_name) AS (
        SELECT claimant_id, normalized_name FROM pg_temp.nominal_candidate_overflow
        UNION
        SELECT peer.claimant_id, peer.normalized_name
        FROM blocked
        JOIN claims AS peer ON peer.claimant_id = blocked.claimant_id OR peer.normalized_name = blocked.normalized_name
    )
    SELECT claim.*, CASE WHEN EXISTS (
               SELECT FROM pg_temp.nominal_candidate_overflow AS overflow WHERE overflow.observation_id = claim.observation_id
           ) THEN 'candidate_budget' ELSE 'competing_candidate_budget' END AS reason
    FROM claims AS claim JOIN blocked USING (claimant_id, normalized_name);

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

    INSERT INTO knowledge.identity_resolution_deferral (
        claimant_id, claim_observation_id, normalized_name, method, rule_version, reason, candidate_budget
    )
    SELECT claimant_id, observation_id, normalized_name, 'nominal_document', 2, reason, candidate_budget
    FROM pg_temp.nominal_candidate_blocked
    ON CONFLICT (claim_observation_id, method, rule_version, reason) WHERE closed_at IS NULL DO NOTHING;
    GET DIAGNOSTICS new_deferrals = ROW_COUNT;
    RETURN new_deferrals;
END;
$$;
