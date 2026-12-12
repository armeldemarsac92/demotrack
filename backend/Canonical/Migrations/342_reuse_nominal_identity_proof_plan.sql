SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE FUNCTION read_model.nominal_identity_publication_proof_at(requested_canonical uuid, requested_alias uuid)
RETURNS SETOF read_model.visible_identity_link
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT proof.* FROM read_model.nominal_identity_publication_proof AS proof
    WHERE (proof.canonical_id, proof.alias_id) = (requested_canonical, requested_alias);
END;
$$;

UPDATE knowledge.identity_publication_proof_adapter
SET pair_lookup = 'read_model.nominal_identity_publication_proof_at'::regproc
WHERE method = 'nominal_document' AND proof_view = 'read_model.nominal_identity_publication_proof'::regclass;
