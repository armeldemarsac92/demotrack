CREATE INDEX declared_employment_employer_observation_idx
    ON read_model.projected_declared_parliamentary_employment (employer_observation_id);

-- Keep the publication view behind an indexed lookup when planning adjacency pages.
CREATE FUNCTION read_model.declared_graph_edges_at(member_id uuid, outgoing boolean, after_edge_id bigint)
RETURNS SETOF read_model.declared_employment_graph_edge
LANGUAGE plpgsql STABLE STRICT ROWS 8 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    observations bigint[];
BEGIN
    IF outgoing THEN
        SELECT array_agg(employment.observation_id) INTO observations
        FROM read_model.projected_declared_parliamentary_employment AS employment
        WHERE employment.person_id = member_id;
    ELSE
        -- An excluded identity link can expose the original employer rather than its canonical identity.
        SELECT array_agg(candidate.observation_id) INTO observations
        FROM (
            SELECT employment.observation_id
            FROM read_model.projected_declared_parliamentary_employment AS employment
            WHERE employment.employer_person_id = member_id
            UNION
            SELECT employment.observation_id
            FROM knowledge.identity_evidence AS actor
            JOIN read_model.projected_declared_parliamentary_employment AS employment
              ON employment.employer_observation_id = actor.observation_id
            WHERE actor.entity_id = member_id
        ) AS candidate;
    END IF;

    IF observations IS NULL THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT edge.* FROM read_model.declared_employment_graph_edge AS edge
    JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (edge.source, edge.revision)
    WHERE edge.observation_id = ANY(observations) AND edge.edge_id > after_edge_id
      AND (CASE WHEN outgoing THEN edge.from_id ELSE edge.to_id END) = member_id;
END;
$$;
