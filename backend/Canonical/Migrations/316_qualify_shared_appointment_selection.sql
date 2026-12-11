-- Align the day keys with the existing raw nomination candidates. The
-- signature is a possible key before the documentary rule checks its proof.
DO $migration$
DECLARE
    definition text := pg_get_functiondef('knowledge.refresh_reconciliation_appointments(bigint[])'::regprocedure);
    old_date constant text := 'decision.signed_on IS NOT NULL AND decision.effective_on IS NULL';
BEGIN
    IF strpos(definition, old_date) = 0 THEN
        RAISE EXCEPTION 'Unexpected appointment index definition';
    END IF;
    definition := replace(definition, old_date, 'decision.signed_on IS NOT NULL AND detail.government_act_silent');
    EXECUTE replace(definition, 'FROM read_model.nominal_decision AS decision',
        'FROM read_model.nominal_decision AS decision JOIN ingestion.nominal_decision_observation AS detail USING (observation_id)');
END
$migration$;

SELECT knowledge.refresh_reconciliation_appointments(
    ARRAY(SELECT observation_id FROM read_model.projected_nominal_decision));

CREATE FUNCTION knowledge.reconciliation_dated_appointments(
    subject_name text, starts_on date, claim_source text, claimant uuid, observed_on date)
RETURNS TABLE (decision_id bigint, exhausted boolean)
LANGUAGE sql STABLE AS $$
    WITH hits AS MATERIALIZED (
        SELECT candidate.observation_id, count(*) OVER () >= 21 AS exhausted
        FROM knowledge.reconciliation_candidates('public', 'appointment', ARRAY[
            ROW('appointment-day', jsonb_build_array($1, to_char($2, 'YYYY-MM-DD'))::text)
                ::knowledge.reconciliation_block_key
        ]) AS candidate
    )
    SELECT hit.observation_id, hit.exhausted
    FROM hits AS hit
    LEFT JOIN LATERAL (
        SELECT true AS eligible FROM read_model.nominal_decision AS decision
        WHERE NOT hit.exhausted AND decision.observation_id = hit.observation_id AND decision.normalized_name = $1
          AND decision.decision_kind = 'nomination' AND decision.source <> $3
          AND decision.subject_id <> $4 AND decision.published_on <= $5
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
        OFFSET 0
    ) AS proof ON true
    WHERE hit.exhausted OR proof.eligible;
$$;

-- A transaction-local opt-in lets qualification run both sources of dated
-- nominations through the same proof checks, arbiter and transition writer.
DO $migration$
DECLARE
    definition text := pg_get_functiondef('knowledge.stage_nominal_candidate_evidence(integer)'::regprocedure);
    change record;
BEGIN
    FOR change IN
        SELECT * FROM (VALUES
            ('probe_limit integer := candidate_budget + 1;',
             'probe_limit integer := candidate_budget + 1;
    use_shared_appointments boolean :=
        current_setting(''demotrack.qualification_appointment_index'', true) IS NOT DISTINCT FROM ''on'';'),
            ('reference.reference_id AS citation, false AS dated',
             'reference.reference_id AS citation, false AS dated, false AS index_exhausted'),
            ('chosen.decision_id, '''', false', 'chosen.decision_id, '''', false, false'),
            ('chosen.decision_id, '''', true', 'chosen.decision_id, '''', true, false'),
            ('(decision.decision_kind = ''nomination'' AND (decision.effective_on = claim.starts_on',
             '(NOT use_shared_appointments AND decision.decision_kind = ''nomination'' AND (decision.effective_on = claim.starts_on'),
            ('WHERE claim.starts_on IS NOT NULL;',
             'WHERE claim.starts_on IS NOT NULL
    UNION ALL
    SELECT claim.claimant_id, claim.observation_id, claim.normalized_name, chosen.decision_id, '''', true, chosen.exhausted
    FROM claims AS claim
    CROSS JOIN LATERAL knowledge.reconciliation_dated_appointments(
        claim.normalized_name, claim.starts_on, claim.source, claim.claimant_id, claim.observed_on) AS chosen
    WHERE use_shared_appointments AND claim.starts_on IS NOT NULL;'),
            ('SELECT claimant_id, observation_id, normalized_name FROM pg_temp.nominal_candidate_evidence',
             'SELECT claimant_id, observation_id, normalized_name, bool_or(index_exhausted) AS index_exhausted
    FROM pg_temp.nominal_candidate_evidence'),
            ('HAVING count(DISTINCT decision_id) > candidate_budget;',
             'HAVING count(DISTINCT decision_id) > candidate_budget OR bool_or(index_exhausted);'),
            ('SELECT claimant_id, observation_id, normalized_name, ''nominal_document'', 2, reason, candidate_budget
    FROM pg_temp.nominal_candidate_blocked',
             'SELECT blocked.claimant_id, blocked.observation_id, blocked.normalized_name, ''nominal_document'', 2,
           blocked.reason, CASE WHEN overflow.index_exhausted THEN 20 ELSE candidate_budget END
    FROM pg_temp.nominal_candidate_blocked AS blocked
    LEFT JOIN pg_temp.nominal_candidate_overflow AS overflow ON overflow.observation_id = blocked.observation_id')
        ) AS patch(before, after)
    LOOP
        IF length(definition) - length(replace(definition, change.before, '')) <> length(change.before) THEN
            RAISE EXCEPTION 'Unexpected revision of the nominal candidate stage: %', change.before;
        END IF;
        definition := replace(definition, change.before, change.after);
    END LOOP;
    EXECUTE definition;
END
$migration$;
