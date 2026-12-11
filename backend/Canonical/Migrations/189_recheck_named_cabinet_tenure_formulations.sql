UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
FROM read_model.position_documentary_names AS names
WHERE names.observation_id = claim.observation_id AND NOT claim.pending
  AND names.organization_name ~* $pattern$^cabinet de (Monsieur|Madame) [^,;]+, lorsqu['’](il|elle) était [^;]+$$pattern$
  AND EXISTS (SELECT FROM ingestion.public_observation_by_id(claim.observation_id))
  AND NOT EXISTS (
      SELECT FROM read_model.nominal_identity_link_evidence AS evidence
      WHERE evidence.claim_observation_id = claim.observation_id
  );
