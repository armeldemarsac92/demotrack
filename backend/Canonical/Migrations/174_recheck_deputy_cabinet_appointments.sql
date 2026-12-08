UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
FROM ingestion.position_observation AS role
WHERE role.observation_id = claim.observation_id
  AND role.position_kind = 'ministerial_cabinet'
  AND NOT claim.pending
  AND (
      role.normalized_title IN ('chef adjoint de cabinet', 'chef adjoint du cabinet',
                                'cheffe adjointe de cabinet', 'cheffe adjointe du cabinet')
      OR role.normalized_title LIKE ANY (ARRAY['chef adjoint du cabinet %', 'cheffe adjointe du cabinet %'])
  );
