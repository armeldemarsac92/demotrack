CREATE FUNCTION read_model.identity_has_confirmed_alias(anchor_id uuid) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM read_model.identity_link_neighbors(anchor_id)) THEN
        RETURN false;
    END IF;

    RETURN EXISTS (SELECT FROM read_model.identity_link AS link WHERE link.canonical_id = anchor_id);
END;
$$;
