-- A confirmed direction can depend on a competitor that the old rule left
-- ambiguous. Recheck each affected summary edition once with the C# matcher.
CREATE TABLE operations.mandate_summary_recovery (batch_id uuid PRIMARY KEY);

INSERT INTO operations.mandate_summary_recovery (batch_id)
SELECT DISTINCT summary.batch_id
FROM knowledge.identity_candidate decision
JOIN ingestion.observation summary ON summary.id = decision.decision_observation_id
WHERE (decision.method, decision.rule_version) = ('mandate_summary', 1)
  AND decision.state IN ('confirmed', 'ambiguous');
