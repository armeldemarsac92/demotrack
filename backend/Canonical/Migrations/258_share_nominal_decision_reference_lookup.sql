-- Locate projected decisions by the indexed citation keys. Callers still
-- decide which visible editions, acts and dates can corroborate an observation.
CREATE FUNCTION read_model.nominal_decisions_by_reference(reference_id text, subject_name text)
RETURNS TABLE (observation_id bigint, source text, text_id text, article_id text)
LANGUAGE sql STABLE AS $$
    SELECT decision.observation_id, decision.source, decision.text_id, decision.article_id
    FROM read_model.projected_nominal_decision AS decision
    WHERE decision.text_id = $1 AND decision.normalized_name = $2
    UNION ALL
    SELECT decision.observation_id, decision.source, decision.text_id, decision.article_id
    FROM read_model.projected_nominal_decision AS decision
    WHERE decision.article_id = $1 AND decision.normalized_name = $2
    UNION ALL
    SELECT decision.observation_id, decision.source, decision.text_id, decision.article_id
    FROM read_model.projected_nominal_decision AS decision
    WHERE decision.text_id = split_part($1, '#', 1)
      AND decision.article_id = split_part($1, '#', 2)
      AND decision.article_id <> '' AND decision.normalized_name = $2;
$$;

-- Reuse the lookup in the existing budgeted resolver without changing its
-- visibility filters, deferral lifecycle or the other candidate paths.
DO $migration$
DECLARE
    old_lookup constant text := $lookup$FROM (
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE text_id = reference.reference_id AND normalized_name = claim.normalized_name
            UNION ALL
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE article_id = reference.reference_id AND normalized_name = claim.normalized_name
            UNION ALL
            SELECT observation_id FROM read_model.projected_nominal_decision
            WHERE text_id = split_part(reference.reference_id, '#', 1)
              AND article_id = split_part(reference.reference_id, '#', 2)
              AND article_id <> '' AND normalized_name = claim.normalized_name
        ) AS cited$lookup$;
    definition text := pg_get_functiondef('knowledge.stage_nominal_candidate_evidence(integer)'::regprocedure);
BEGIN
    IF length(definition) - length(replace(definition, old_lookup, '')) <> length(old_lookup) THEN
        RAISE EXCEPTION 'Unexpected nominal candidate reference lookup';
    END IF;
    EXECUTE replace(definition, old_lookup,
        'FROM read_model.nominal_decisions_by_reference(reference.reference_id, claim.normalized_name) AS cited');
END
$migration$;
