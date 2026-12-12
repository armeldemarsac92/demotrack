CREATE FUNCTION read_model.shared_employments_at(observation_ids bigint[])
RETURNS SETOF read_model.shared_employment_candidate
LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT employment.* FROM read_model.shared_employment_candidate AS employment
    WHERE employment.observation_id = ANY(observation_ids);
$$;
