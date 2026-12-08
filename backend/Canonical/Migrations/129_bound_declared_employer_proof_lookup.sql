CREATE FUNCTION read_model.declared_parliamentary_employer_at(position_id bigint)
RETURNS TABLE (employer_person_id uuid, employer_position_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    -- Keep the proof plan local to this point lookup, even for mixed pages of positions.
    RETURN QUERY
    SELECT employment.employer_person_id, employment.employer_position_observation_id
    FROM read_model.declared_parliamentary_employment AS employment
    WHERE employment.observation_id = position_id
    LIMIT 1;
END;
$$;
