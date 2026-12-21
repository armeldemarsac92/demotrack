-- Restored databases drive both graph incidence and alias resolution from
-- the publication index. A new signed career has its own proof family even
-- when the same holder already has an archived career.
DO $archive$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NULL THEN
        RETURN;
    END IF;

    -- Share the documentary checks from 458. The exclusion walk cannot call
    -- its own final veto, so only direct denials apply inside that walk.
    CREATE VIEW knowledge.supported_registry_career AS
    SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.reference_id,
           d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
           (s.evidence).registry_role, (s.evidence).registry_org, (s.evidence).employment, (s.evidence).employer,
           (s.evidence).witness_proof AS witness, (s.evidence).former, (s.evidence).appointment, (s.evidence).registration,
           (s.evidence).plan, (s.evidence).plan_org, (s.evidence).branch, (s.evidence).representative_proof AS registrant
    FROM knowledge.identity_candidate AS d
    CROSS JOIN LATERAL (
        SELECT id, current_state FROM knowledge.identity_resolution_transition AS t
        WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
              (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
        ORDER BY t.id DESC LIMIT 1
    ) AS recent
    JOIN knowledge.career_support AS s ON s.transition_id = recent.id
    WHERE (d.method, d.rule_version, d.state, recent.current_state) = ('signed_mandate_employment', 1, 'confirmed', 'confirmed')
      AND knowledge.career_support_current(s.evidence);

    CREATE VIEW read_model.registry_career_neighbors AS
    SELECT proof.canonical_id, proof.alias_id FROM knowledge.supported_registry_career proof
    WHERE NOT EXISTS (
        SELECT FROM knowledge.position appointment, knowledge.position former
        WHERE (appointment.observation_id, former.observation_id) = (proof.appointment, proof.former)
          AND EXISTS (SELECT FROM knowledge.identity_exclusion_partners(appointment.person_id) p WHERE p = former.person_id)
    );

    CREATE OR REPLACE VIEW knowledge.current_career_support AS
    SELECT proof.* FROM knowledge.supported_registry_career proof
    WHERE NOT read_model.independent_identity_excluded(proof.canonical_id, proof.alias_id)
      AND NOT EXISTS (
          SELECT FROM knowledge.position appointment, knowledge.position former
          WHERE (appointment.observation_id, former.observation_id) = (proof.appointment, proof.former)
            AND read_model.independent_identity_excluded(appointment.person_id, former.person_id)
      );

    CREATE VIEW read_model.registry_career_link AS
    SELECT canonical_id, alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
           reference_id, 2 AS rule_version, 'lobbying_documented_cabinet'::text AS method,
           canonical_observation_id, alias_observation_id, NULL::text AS provider_entity_id
    FROM knowledge.current_career_support;

    INSERT INTO knowledge.identity_publication_proof_adapter(method, proof_view, neighbor_view, direct_rule_version)
    VALUES ('signed_mandate_employment', 'read_model.registry_career_link', 'read_model.registry_career_neighbors', 1);

    PERFORM knowledge.refresh_identity_publication(ARRAY(
        SELECT DISTINCT subject_id FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('signed_mandate_employment', 1, 'confirmed')
    ));
END;
$archive$;
