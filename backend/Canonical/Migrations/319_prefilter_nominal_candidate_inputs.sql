-- Skip the visibility proof for inputs with no possible nominal candidate.
DO $migration$
DECLARE
    definition text := pg_get_functiondef('knowledge.stage_nominal_candidate_evidence(integer)'::regprocedure);
    previous constant text := $filter$    ), claims AS MATERIALIZED (
        SELECT input.*, assignment.observed_on, assignment.effective_to
        FROM inputs AS input$filter$;
    replacement constant text := $filter$    ), candidate_inputs AS MATERIALIZED (
        -- Both legacy cessation paths require a projected decision of this
        -- name. The indexed path requires at least one of its exact keys.
        -- Keep every input of a possible claim for citation/date grouping.
        SELECT input.* FROM inputs AS input
        WHERE NOT use_shared_appointments OR EXISTS (
            SELECT FROM read_model.projected_nominal_decision AS decision
            WHERE decision.normalized_name = input.normalized_name
        ) OR EXISTS (
            SELECT FROM knowledge.identity_reference_claim AS reference
            CROSS JOIN LATERAL (
                VALUES (reference.reference_id),
                    (CASE WHEN split_part(reference.reference_id, '#', 2) <> ''
                          THEN split_part(reference.reference_id, '#', 1) || '#' || split_part(reference.reference_id, '#', 2) END)
            ) AS key(value)
            WHERE (reference.observation_id, reference.rule_version) = (input.observation_id, 2)
              AND key.value IS NOT NULL
              AND EXISTS (
                  SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                  WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                      = ('public', 'appointment', 'official-reference', jsonb_build_array(input.normalized_name, key.value)::text)
                  OFFSET 0
              )
        ) OR EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS dated
            WHERE dated.observation_id = input.observation_id
              AND EXISTS (
                  SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                  WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                      = ('public', 'appointment', 'appointment-day',
                         jsonb_build_array(input.normalized_name, to_char(dated.starts_on, 'YYYY-MM-DD'))::text)
                  OFFSET 0
              )
        )
    ), claims AS MATERIALIZED (
        SELECT input.*, assignment.observed_on, assignment.effective_to
        FROM candidate_inputs AS input$filter$;
BEGIN
    IF length(definition) - length(replace(definition, previous, '')) <> length(previous) THEN
        RAISE EXCEPTION 'Unexpected revision of the nominal candidate stage';
    END IF;
    EXECUTE replace(definition, previous, replacement);
END
$migration$;
