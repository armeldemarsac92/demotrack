CREATE FUNCTION read_model.is_redundant_lobbying_position(canonical_id uuid, alias_id uuid, observation_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS corroborated
        WHERE (corroborated.canonical_id, corroborated.alias_id, corroborated.registry_position_observation_id) = ($1, $2, $3)
          AND NOT read_model.identity_link_excluded($1, $2)
    );
$$;
