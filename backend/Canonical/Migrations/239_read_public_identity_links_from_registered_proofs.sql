CREATE VIEW read_model.nominal_identity_publication_proof AS
SELECT proof.*, 'nominal_document'::text AS method,
       proof.claim_observation_id AS canonical_observation_id, proof.decision_observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS proof;

CREATE VIEW read_model.hatvp_parliament_identity_publication_proof AS
SELECT DISTINCT ON (proof.canonical_id, proof.alias_id)
       proof.canonical_id, proof.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       proof.reference_id, 1 AS rule_version, 'exact_hatvp_parliament_declaration'::text AS method,
       proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key AS provider_entity_id
FROM read_model.hatvp_parliament_identity_link_evidence AS proof
ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id;

UPDATE knowledge.identity_publication_proof_adapter AS adapter
SET proof_view = registered.proof_view
FROM (VALUES
    ('nominal_document', 'read_model.nominal_identity_publication_proof'::regclass),
    ('exact_provider_id', 'read_model.assemblee_identity_link_evidence'::regclass),
    ('exact_hatvp_parliament_declaration', 'read_model.hatvp_parliament_identity_publication_proof'::regclass),
    ('official_position_affiliation', 'read_model.official_position_affiliation_link_evidence'::regclass)
) AS registered(method, proof_view)
WHERE registered.method = adapter.method AND adapter.proof_view IS NULL;

-- A projected pair selects its own proof adapters. Neighbor adapters stay
-- independent so an exclusion can be enforced without revisiting publication.
CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid)
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    proof_view regclass;
BEGIN
    IF read_model.identity_link_excluded(canonical, alias) THEN
        RETURN;
    END IF;

    FOR proof_view IN
        SELECT DISTINCT adapter.proof_view
        FROM knowledge.identity_publication_link AS projected
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE (projected.canonical_id, projected.alias_id) = (canonical, alias)
          AND adapter.proof_view IS NOT NULL
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT * FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = ($1, $2)', proof_view
        ) USING canonical, alias;
    END LOOP;
END;
$$;

CREATE OR REPLACE VIEW read_model.visible_identity_link AS
SELECT pair.canonical_id, pair.alias_id, proof.claim_observation_id, proof.decision_observation_id,
       proof.reference_id, proof.rule_version, proof.method, proof.canonical_observation_id,
       proof.alias_observation_id, proof.provider_entity_id
FROM (
    SELECT DISTINCT projected.canonical_id, projected.alias_id
    FROM knowledge.identity_publication_link AS projected
) AS pair
CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(pair.canonical_id, pair.alias_id) AS proof;

CREATE OR REPLACE FUNCTION read_model.identity_anchor(requested_id uuid)
RETURNS uuid LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    projected_anchor uuid;
    can_form_cycle boolean;
    visible_anchor uuid;
BEGIN
    SELECT projected.canonical_id, projected.can_form_cycle INTO projected_anchor, can_form_cycle
    FROM knowledge.identity_publication_anchor AS projected WHERE projected.alias_id = requested_id;
    IF NOT FOUND THEN
        RETURN requested_id;
    END IF;

    IF projected_anchor IS NOT NULL AND NOT can_form_cycle THEN
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.visible_identity_links_for_pair(projected_anchor, requested_id) AS link
        LIMIT 1;
    ELSE
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.identity_link AS link WHERE link.alias_id = requested_id
        LIMIT 1;
    END IF;

    RETURN coalesce(visible_anchor, requested_id);
END;
$$;
