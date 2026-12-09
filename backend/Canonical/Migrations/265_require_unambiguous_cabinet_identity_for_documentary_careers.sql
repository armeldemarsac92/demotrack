-- An adapter that includes dependent evidence can expose the independent
-- subset used to arbitrate prerequisites.
ALTER TABLE knowledge.identity_publication_proof_adapter ADD COLUMN independent_proof_view regclass;

CREATE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid, independent_only boolean)
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    proof_view regclass;
BEGIN
    IF read_model.identity_link_excluded(canonical, alias) THEN
        RETURN;
    END IF;

    FOR proof_view IN
        SELECT DISTINCT CASE WHEN independent_only
                       THEN coalesce(adapter.independent_proof_view, adapter.proof_view)
                       ELSE adapter.proof_view END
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

CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid)
RETURNS SETOF read_model.visible_identity_link LANGUAGE sql STABLE STRICT AS $$
    SELECT * FROM read_model.visible_identity_links_for_pair(canonical, alias, false);
$$;

CREATE FUNCTION read_model.identity_link_closes_cycle(canonical_id uuid, alias_id uuid, independent_only boolean)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN EXISTS (
        WITH RECURSIVE reachable(id) AS (
            VALUES ($1)
            UNION
            SELECT edge.canonical_id
            FROM reachable
            JOIN knowledge.identity_publication_link AS edge ON edge.alias_id = reachable.id
            WHERE reachable.id <> $2
              AND EXISTS (
                  SELECT FROM read_model.visible_identity_links_for_pair(edge.canonical_id, edge.alias_id, $3)
              )
        )
        SELECT FROM reachable WHERE id = $2
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_closes_cycle(canonical_id uuid, alias_id uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.identity_link_closes_cycle(canonical_id, alias_id, false);
$$;

CREATE FUNCTION read_model.identity_link_allows_publication(canonical uuid, alias uuid, independent_only boolean)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    projected record;
BEGIN
    SELECT anchor.canonical_id, anchor.can_form_cycle INTO projected
    FROM knowledge.identity_publication_anchor AS anchor WHERE anchor.alias_id = alias;
    IF NOT FOUND OR projected.canonical_id IS NOT NULL AND projected.canonical_id <> canonical THEN
        RETURN false;
    END IF;
    IF projected.can_form_cycle AND read_model.identity_link_closes_cycle(canonical, alias, independent_only) THEN
        RETURN false;
    END IF;
    IF projected.canonical_id IS NOT NULL THEN
        RETURN true;
    END IF;

    RETURN NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS competing
        WHERE competing.alias_id = alias AND competing.canonical_id <> canonical
          AND EXISTS (
              SELECT FROM read_model.visible_identity_links_for_pair(competing.canonical_id, competing.alias_id, independent_only)
          )
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_allows_publication(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.identity_link_allows_publication(canonical, alias, false);
$$;

CREATE OR REPLACE FUNCTION read_model.cabinet_appointment_anchor(subject_id uuid)
RETURNS uuid LANGUAGE sql STABLE STRICT SET jit = off AS $$
    WITH projected AS MATERIALIZED (
        SELECT DISTINCT link.canonical_id FROM knowledge.identity_publication_link AS link
        WHERE link.alias_id = subject_id
    ), proofs AS MATERIALIZED (
        SELECT DISTINCT proof.canonical_id, proof.method
        FROM projected
        CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(projected.canonical_id, subject_id, true) AS proof
    )
    SELECT CASE
        -- A source-only appointment is usable unless a projected appointment
        -- has been rejected, or a different identity has independent support.
        WHEN NOT EXISTS (SELECT FROM proofs) AND NOT EXISTS (
            SELECT FROM knowledge.identity_publication_link AS link
            WHERE link.alias_id = subject_id AND link.method IN ('nominal_document', 'government_appointment')
        ) THEN subject_id
        ELSE (
            SELECT DISTINCT proof.canonical_id FROM proofs AS proof
            WHERE proof.method IN ('nominal_document', 'government_appointment')
              AND read_model.identity_link_allows_publication(proof.canonical_id, subject_id, true)
        )
    END;
$$;

-- Exclusion traversal needs the original evidence with its source checks.
-- The additional public guard below consumes exclusion decisions, so it
-- cannot itself be used as evidence in that traversal.
CREATE VIEW read_model.lobbying_documented_source_proof AS
SELECT (decision.proof).*
FROM knowledge.lobbying_confirmed_decision_evidence AS decision
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = decision.transition_id
WHERE CASE
    WHEN knowledge.is_lobbying_attested_employment((decision.proof).publisher_position_observation_id)
        THEN mobility.transition_id IS NULL AND read_model.lobbying_attested_employment_proof_visible(decision.proof)
    WHEN mobility.transition_id IS NULL THEN read_model.lobbying_documented_proof_visible(decision.proof)
    ELSE read_model.lobbying_mobility_proof_visible(decision.proof, mobility)
END;

CREATE VIEW read_model.independent_lobbying_identity_link AS
SELECT proof.canonical_id, proof.alias_id,
       NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       'siren:' || proof.siren AS reference_id, 2 AS rule_version,
       CASE
           WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
           WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
           ELSE 'lobbying_documented_management'
       END AS method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.lobbying_documented_source_proof AS proof
WHERE proof.cabinet_decision_observation_id IS NULL
   OR knowledge.is_lobbying_attested_employment(proof.publisher_position_observation_id);

UPDATE knowledge.identity_publication_proof_adapter
SET neighbor_view = 'read_model.lobbying_documented_source_proof'::regclass,
    independent_proof_view = 'read_model.independent_lobbying_identity_link'::regclass
WHERE method = 'documented_lobbying_career';

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT proof.*
FROM read_model.lobbying_documented_source_proof AS proof
WHERE CASE
    WHEN proof.cabinet_decision_observation_id IS NULL THEN true
    -- This branch establishes the dated appointment independently of identity consolidation.
    WHEN knowledge.is_lobbying_attested_employment(proof.publisher_position_observation_id) THEN true
    ELSE EXISTS (
        SELECT FROM read_model.nominal_decision AS appointment
        WHERE appointment.observation_id = proof.cabinet_decision_observation_id
          AND read_model.cabinet_appointment_anchor(appointment.subject_id) = proof.canonical_id
    )
END;
