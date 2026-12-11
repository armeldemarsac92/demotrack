-- Read the exact legal-unit decision alongside the career proof in its staging snapshot.
DO $migration$
DECLARE
    old_dependencies constant text := $dependencies$CASE WHEN record_identity_dependencies
                  AND ((candidate).evidence).cabinet_decision_observation_id IS NOT NULL
                  AND NOT knowledge.is_lobbying_attested_employment(((candidate).evidence).publisher_position_observation_id)
                THEN ARRAY(SELECT knowledge.cabinet_appointment_identity_inputs(
                    ((candidate).evidence).canonical_id, ((candidate).evidence).cabinet_decision_observation_id))
                ELSE '{}'::bigint[] END$dependencies$;
    new_dependencies constant text := $dependencies$CASE WHEN record_identity_dependencies THEN ARRAY(
               WITH proof_source AS MATERIALIZED (
                   SELECT knowledge.is_lobbying_attested_employment(
                       ((candidate).evidence).publisher_position_observation_id) AS attested_employment
               )
               SELECT support.id
               FROM proof_source
               CROSS JOIN LATERAL knowledge.cabinet_appointment_identity_inputs(
                   ((candidate).evidence).canonical_id,
                   CASE WHEN NOT proof_source.attested_employment THEN
                       ((candidate).evidence).cabinet_decision_observation_id END
               ) AS support(id)
               UNION ALL
               SELECT latest.id
               FROM proof_source
               JOIN knowledge.identity_candidate AS decision
                 ON (decision.method, decision.rule_version, decision.claim_observation_id,
                     decision.decision_observation_id, decision.reference_id) =
                    ('exact_legal_unit_siren', 1,
                     coalesce((candidate).legal_organization_observation_id,
                         -- For attested employment the publisher slot holds the official legal observation.
                         CASE WHEN proof_source.attested_employment THEN
                             ((candidate).evidence).publisher_organization_observation_id END),
                     ((candidate).evidence).registry_organization_observation_id, ((candidate).evidence).siren)
               CROSS JOIN LATERAL knowledge.identity_latest_transition(decision.method, decision.rule_version,
                   decision.claim_observation_id, decision.decision_observation_id) AS latest
               WHERE decision.state = 'confirmed' AND latest.current_state = 'confirmed'
           ) ELSE '{}'::bigint[] END$dependencies$;
    definition text := pg_get_functiondef(
        'knowledge.stage_lobbying_career_candidates(text,text,bigint,bigint,bigint[],boolean,boolean,boolean)'::regprocedure);
BEGIN
    IF length(definition) - length(replace(definition, old_dependencies, '')) <> length(old_dependencies) THEN
        RAISE EXCEPTION 'Unexpected lobbying career staging dependency expression';
    END IF;
    EXECUTE replace(definition, old_dependencies, new_dependencies);
END
$migration$;
