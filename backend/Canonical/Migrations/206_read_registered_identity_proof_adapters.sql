CREATE VIEW read_model.visible_lobbying_identity_link AS
SELECT proof.*
FROM read_model.lobbying_documented_identity_link_evidence AS proof
WHERE CASE proof.method
    WHEN 'lobbying_documented_cabinet' THEN read_model.has_complete_cabinet_identity_proof(proof.canonical_id, proof.alias_id)
    ELSE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id)
END;

CREATE TABLE knowledge.identity_publication_proof_adapter (
    method text PRIMARY KEY,
    proof_view regclass NOT NULL
);

INSERT INTO knowledge.identity_publication_proof_adapter (method, proof_view) VALUES
    ('government_appointment', 'read_model.visible_government_identity_link'::regclass),
    ('documented_lobbying_career', 'read_model.visible_lobbying_identity_link'::regclass);

-- A projected pair can be read from its registered document proof adapters.
-- Rules still covered by the combined view use that view for the whole pair.
CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid)
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    proof_views regclass[];
    all_registered boolean;
    proof_view regclass;
BEGIN
    SELECT array_agg(DISTINCT adapter.proof_view), bool_and(adapter.proof_view IS NOT NULL)
    INTO proof_views, all_registered
    FROM knowledge.identity_publication_link AS projected
    LEFT JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
    WHERE (projected.canonical_id, projected.alias_id) = (canonical, alias);

    IF proof_views IS NULL THEN
        RETURN;
    END IF;
    IF NOT all_registered THEN
        RETURN QUERY
        SELECT proof.* FROM read_model.visible_identity_link AS proof
        WHERE (proof.canonical_id, proof.alias_id) = (canonical, alias);
        RETURN;
    END IF;

    FOREACH proof_view IN ARRAY proof_views LOOP
        RETURN QUERY EXECUTE format(
            'SELECT * FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = ($1, $2)', proof_view
        ) USING canonical, alias;
    END LOOP;
END;
$$;
