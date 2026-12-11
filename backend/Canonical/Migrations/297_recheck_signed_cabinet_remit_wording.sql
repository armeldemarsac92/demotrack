WITH cabinet_roles AS NOT MATERIALIZED (
    SELECT observation_id, effective_to, normalized_title ~
        '^(conseiller( special| technique)? (en charge|charge)|conseillere( speciale| technique)? (en charge|chargee)) (de|du|des|d) .+'
        AS has_charge_remit
    FROM ingestion.position_observation
    WHERE position_kind = 'ministerial_cabinet'
), affected AS (
    SELECT rejection.claimant_id
    FROM knowledge.identity_evidence_rejection AS rejection
    JOIN cabinet_roles AS role ON role.observation_id = rejection.claim_observation_id
    JOIN read_model.position_documentary_names AS names ON names.observation_id = role.observation_id
    WHERE rejection.method = 'nominal_document'
      AND rejection.evidence_basis = 'independent_appointment'
      AND rejection.reason = 'unverified_signed_cabinet_appointment'
      AND rejection.closed_at IS NULL
      AND (role.has_charge_remit OR names.organization_name ~* (
          '^[[:space:]]*cabinet[[:space:]]+(du[[:space:]]+ministre[[:space:]]+délégué|' ||
          'de[[:space:]]+la[[:space:]]+ministre[[:space:]]+déléguée)[[:space:]]+auprès[[:space:]]+.+,' ||
          '[[:space:]]+chargée?[[:space:]]+[^,]+,.+[[:space:]]+et[[:space:]]+.+'
      ))
    UNION
    -- A stored cessation may contradict a confirmation reached before the remit wording was recognized.
    SELECT candidate.claimant_id
    FROM knowledge.identity_candidate AS candidate
    JOIN knowledge.dated_appointment_claim AS claim
        ON (claim.observation_id, claim.claimant_id) = (candidate.claim_observation_id, candidate.claimant_id)
    JOIN cabinet_roles AS role ON role.observation_id = claim.observation_id AND role.has_charge_remit
    CROSS JOIN LATERAL ingestion.public_observation_by_id(claim.observation_id) AS observed
    WHERE candidate.method = 'nominal_document' AND candidate.state = 'confirmed' AND candidate.reference_id = ''
      AND EXISTS (
          SELECT FROM read_model.nominal_decision AS cessation
          WHERE cessation.normalized_name = claim.normalized_name AND cessation.source <> claim.source
            AND cessation.subject_id <> claim.claimant_id AND cessation.decision_kind = 'fin_fonctions'
            AND cessation.effective_on >= claim.starts_on AND cessation.effective_on < role.effective_to
            AND cessation.published_on <= observed.observed_on
            AND EXISTS (SELECT FROM ingestion.public_observation_by_id(cessation.observation_id))
      )
)
INSERT INTO knowledge.nominal_evidence_recheck (claimant_id)
SELECT claimant_id FROM affected
ON CONFLICT (claimant_id) DO UPDATE
SET attempts = 0, next_attempt_at = statement_timestamp(), completed_at = NULL, failed_at = NULL
WHERE nominal_evidence_recheck.completed_at IS NOT NULL OR nominal_evidence_recheck.failed_at IS NOT NULL;
