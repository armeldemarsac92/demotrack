-- Only a positive documentary lookup may resolve a person. The candidate
-- index can avoid planning the other evidence families for an absent alias
-- or for the very same representative whose link was already established.
CREATE FUNCTION read_model.person_representatives(requested uuid, except_root uuid DEFAULT NULL)
RETURNS TABLE(canonical_id uuid) LANGUAGE plpgsql STABLE ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.public_link_candidate candidate
        WHERE candidate.alias_id = requested AND candidate.canonical_id IS DISTINCT FROM except_root
    ) THEN
        RETURN QUERY
        SELECT link.canonical_id FROM read_model.current_person_link link
        WHERE link.alias_id = requested AND link.canonical_id IS DISTINCT FROM except_root;
    END IF;
END;
$$;
