-- Keep visibility checks keyed to the assignment and citation before applying
-- the existing limits to visible decisions. OFFSET 0 keeps each keyed lookup
-- from being pulled into a join over the whole view.
DO $migration$
DECLARE
    old_names constant text := $names$JOIN read_model.position_documentary_names AS names ON names.observation_id = input.observation_id
        WHERE names.person_name IS NOT NULL AND names.organization_name IS NOT NULL$names$;
    new_names constant text := $names$JOIN LATERAL (
            SELECT 1
            FROM read_model.position_documentary_names AS names
            WHERE names.observation_id = input.observation_id
              AND names.person_name IS NOT NULL AND names.organization_name IS NOT NULL
            OFFSET 0
        ) AS names ON true$names$;
    old_citation constant text := $citation$SELECT decision.observation_id AS decision_id
        FROM read_model.nominal_decisions_by_reference(reference.reference_id, claim.normalized_name) AS cited
        JOIN read_model.nominal_decision AS decision USING (observation_id)
        WHERE decision.source <> claim.source AND decision.subject_id <> claim.claimant_id
          AND decision.decision_kind IN ('nomination', 'fin_fonctions') AND decision.published_on <= claim.observed_on
        LIMIT probe_limit$citation$;
    new_citation constant text := $citation$WITH cited AS MATERIALIZED (
            SELECT observation_id
            FROM read_model.nominal_decisions_by_reference(reference.reference_id, claim.normalized_name)
        )
        SELECT decision.observation_id AS decision_id
        FROM cited
        CROSS JOIN LATERAL (
            SELECT decision.observation_id
            FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = cited.observation_id
              AND decision.source <> claim.source AND decision.subject_id <> claim.claimant_id
              AND decision.decision_kind IN ('nomination', 'fin_fonctions') AND decision.published_on <= claim.observed_on
            OFFSET 0
        ) AS decision
        LIMIT probe_limit$citation$;
    definition text := pg_get_functiondef('knowledge.stage_nominal_candidate_evidence(integer)'::regprocedure);
BEGIN
    IF length(definition) - length(replace(definition, old_names, '')) <> length(old_names) THEN
        RAISE EXCEPTION 'Unexpected nominal candidate documentary names lookup';
    END IF;
    IF length(definition) - length(replace(definition, old_citation, '')) <> length(old_citation) THEN
        RAISE EXCEPTION 'Unexpected nominal candidate citation lookup';
    END IF;
    EXECUTE replace(replace(definition, old_names, new_names), old_citation, new_citation);
END
$migration$;
