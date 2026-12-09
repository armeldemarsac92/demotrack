-- A government alias supplies an appointment and a declarant as one proof.
-- Publish the checked proof itself so its two members stay attached to the
-- same dossier and the reader does not have to validate that dossier again.
CREATE VIEW read_model.visible_government_identity_link AS
SELECT proof.canonical_id, proof.alias_id, proof.dila_observation_id AS claim_observation_id,
       proof.jorf_observation_id AS decision_observation_id, proof.reference_id, 1 AS rule_version,
       'government_appointment'::text AS method, proof.dila_observation_id AS canonical_observation_id,
       CASE WHEN proof.alias_id = proof.hatvp_id THEN proof.hatvp_declaration_observation_id
            ELSE proof.jorf_observation_id END AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM read_model.government_identity_proof AS proof
WHERE NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS nominal
    WHERE (nominal.canonical_id, nominal.alias_id) = (proof.canonical_id, proof.alias_id)
);

CREATE OR REPLACE VIEW read_model.visible_identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE link.method <> 'government_appointment'
  AND CASE link.method
      WHEN 'lobbying_documented_cabinet' THEN read_model.has_complete_cabinet_identity_proof(link.canonical_id, link.alias_id)
      ELSE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
  END
UNION ALL
SELECT * FROM read_model.visible_government_identity_link;


-- The published pair identifies which proof families can support the link.
CREATE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid)
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    methods text[];
BEGIN
    SELECT array_agg(method ORDER BY method) INTO methods
    FROM knowledge.identity_publication_link
    WHERE (canonical_id, alias_id) = (canonical, alias);
    IF methods IS NULL THEN
        RETURN;
    END IF;

    IF methods = ARRAY['government_appointment'] THEN
        RETURN QUERY
        SELECT proof.* FROM read_model.visible_government_identity_link AS proof
        WHERE (proof.canonical_id, proof.alias_id) = (canonical, alias);
    ELSE
        RETURN QUERY
        SELECT proof.* FROM read_model.visible_identity_link AS proof
        WHERE (proof.canonical_id, proof.alias_id) = (canonical, alias);
    END IF;
END;
$$;

-- These two documentary rules can attest a nominal decision. Select its
-- persisted identifier once per dossier, after checking publication of at
-- least one of the dossier's two supported identity links.
CREATE FUNCTION read_model.identity_decision_ids_from(anchor uuid, cursor_id bigint)
RETURNS SETOF bigint LANGUAGE sql STABLE STRICT AS $$
    SELECT proof.decision_observation_id
    FROM knowledge.identity_publication_link AS projected
    CROSS JOIN LATERAL (
        SELECT nominal.decision_observation_id
        FROM read_model.nominal_identity_link_evidence AS nominal
        WHERE (nominal.canonical_id, nominal.alias_id) = (projected.canonical_id, projected.alias_id)
          AND nominal.decision_observation_id > cursor_id
          AND NOT read_model.identity_link_excluded(nominal.canonical_id, nominal.alias_id)
    ) AS proof
    WHERE projected.canonical_id = anchor AND projected.method = 'nominal_document'
      AND read_model.identity_link_allows_publication(projected.canonical_id, projected.alias_id)
    UNION
    SELECT proof.jorf_observation_id
    FROM knowledge.government_identity_proof AS stored
    CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(stored.hatvp_id) AS proof
    WHERE stored.canonical_id = anchor AND stored.jorf_observation_id > cursor_id
      AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.hatvp_id)
      AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.jorf_id)
      AND EXISTS (
          SELECT FROM (VALUES (proof.hatvp_id), (proof.jorf_id)) AS member(alias_id)
          WHERE read_model.identity_link_allows_publication(proof.canonical_id, member.alias_id)
            AND NOT EXISTS (
                SELECT FROM read_model.nominal_identity_link_evidence AS nominal
                WHERE (nominal.canonical_id, nominal.alias_id) = (proof.canonical_id, member.alias_id)
            )
      );
$$;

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
        IF NOT EXISTS (
            SELECT FROM knowledge.identity_publication_link
            WHERE alias_id = requested_id AND method <> 'exact_provider_id'
        ) THEN
            SELECT link.canonical_id INTO visible_anchor
            FROM read_model.assemblee_identity_link_evidence AS link
            WHERE (link.alias_id, link.canonical_id) = (requested_id, projected_anchor)
              AND NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
            LIMIT 1;
        ELSE
            SELECT link.canonical_id INTO visible_anchor
            FROM read_model.visible_identity_links_for_pair(projected_anchor, requested_id) AS link
            LIMIT 1;
        END IF;
    ELSE
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.identity_link AS link WHERE link.alias_id = requested_id
        LIMIT 1;
    END IF;

    RETURN coalesce(visible_anchor, requested_id);
END;
$$;
