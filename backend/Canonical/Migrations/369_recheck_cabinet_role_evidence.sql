INSERT INTO knowledge.nominal_evidence_recheck (claimant_id)
SELECT DISTINCT claimant_id
FROM knowledge.identity_evidence_rejection
WHERE method = 'nominal_document' AND rule_version = 2
  AND evidence_basis = 'independent_appointment'
  AND reason = 'unverified_signed_cabinet_appointment'
  AND closed_at IS NULL
ON CONFLICT (claimant_id) DO UPDATE
SET attempts = 0, next_attempt_at = statement_timestamp(), completed_at = NULL, failed_at = NULL
WHERE nominal_evidence_recheck.completed_at IS NOT NULL OR nominal_evidence_recheck.failed_at IS NOT NULL;
