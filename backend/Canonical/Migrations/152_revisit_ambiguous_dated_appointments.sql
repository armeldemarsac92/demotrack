UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
WHERE NOT claim.pending AND EXISTS (
    SELECT FROM knowledge.identity_candidate AS candidate
    WHERE candidate.claimant_id = claim.claimant_id
      AND (candidate.method, candidate.rule_version, candidate.state) = ('nominal_document', 2, 'ambiguous')
      AND candidate.reference_id = '' AND candidate.competition_scope IS NULL
);
