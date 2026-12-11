-- Propagate the budget that actually blocked a claimant through its related candidates.
DO $migration$
DECLARE
    definition text := pg_get_functiondef('knowledge.stage_nominal_candidate_evidence(integer)'::regprocedure);
    change record;
BEGIN
    FOR change IN
        SELECT * FROM (VALUES
            ('blocked(claimant_id, normalized_name) AS (
        SELECT claimant_id, normalized_name FROM pg_temp.nominal_candidate_overflow
        UNION
        SELECT peer.claimant_id, peer.normalized_name',
             'blocked(claimant_id, normalized_name, blocking_budget) AS (
        SELECT claimant_id, normalized_name, CASE WHEN index_exhausted THEN 20 ELSE candidate_budget END
        FROM pg_temp.nominal_candidate_overflow
        UNION
        SELECT peer.claimant_id, peer.normalized_name, blocked.blocking_budget'),
            ('END AS reason
    FROM claims AS claim JOIN blocked USING (claimant_id, normalized_name);',
             'END AS reason, affected.blocking_budget
    FROM claims AS claim
    JOIN (
        SELECT claimant_id, normalized_name, min(blocking_budget) AS blocking_budget
        FROM blocked GROUP BY claimant_id, normalized_name
    ) AS affected USING (claimant_id, normalized_name);'),
            ('INSERT INTO knowledge.identity_resolution_deferral (',
             'UPDATE knowledge.identity_resolution_deferral AS deferred
    SET candidate_budget = blocked.blocking_budget
    FROM pg_temp.nominal_candidate_blocked AS blocked
    WHERE (deferred.method, deferred.rule_version) = (''nominal_document'', 2)
      AND deferred.closed_at IS NULL
      AND (deferred.claim_observation_id, deferred.reason) = (blocked.observation_id, blocked.reason)
      AND deferred.candidate_budget IS DISTINCT FROM blocked.blocking_budget;

    INSERT INTO knowledge.identity_resolution_deferral ('),
            ('SELECT blocked.claimant_id, blocked.observation_id, blocked.normalized_name, ''nominal_document'', 2,
           blocked.reason, CASE WHEN overflow.index_exhausted THEN 20 ELSE candidate_budget END
    FROM pg_temp.nominal_candidate_blocked AS blocked
    LEFT JOIN pg_temp.nominal_candidate_overflow AS overflow ON overflow.observation_id = blocked.observation_id',
             'SELECT blocked.claimant_id, blocked.observation_id, blocked.normalized_name, ''nominal_document'', 2,
           blocked.reason, blocked.blocking_budget
    FROM pg_temp.nominal_candidate_blocked AS blocked')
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
