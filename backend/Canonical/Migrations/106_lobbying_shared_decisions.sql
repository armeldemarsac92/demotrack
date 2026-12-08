ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career')
    ),
    ADD CHECK (method <> 'documented_lobbying_career' OR (rule_version = 1 AND reference_id ~ '^siren:[0-9]{9}$')),
    ADD COLUMN competition_scope text,
    ADD COLUMN lobbying_canonical_person_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'documented_lobbying_career' THEN claim_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id),
    ADD COLUMN lobbying_alias_person_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'documented_lobbying_career' THEN decision_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career')
    );

-- Preserve each complete proof even when the visible evidence edition changes for the same pair.
CREATE TABLE knowledge.lobbying_documented_decision_evidence (
    transition_id bigint PRIMARY KEY,
    proof knowledge.lobbying_documented_identity_link NOT NULL,
    canonical_observation_id bigint GENERATED ALWAYS AS ((proof).canonical_observation_id) STORED NOT NULL,
    alias_observation_id bigint GENERATED ALWAYS AS ((proof).alias_observation_id) STORED NOT NULL,
    rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    method text GENERATED ALWAYS AS ('documented_lobbying_career'::text) STORED NOT NULL,
    FOREIGN KEY (transition_id, canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_resolution_transition (id, claim_observation_id, decision_observation_id, rule_version, method)
);

CREATE FUNCTION knowledge.lobbying_documentary_competition_scope(proof knowledge.lobbying_documented_identity_link)
RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT CASE WHEN (proof).cabinet_decision_observation_id IS NULL
                THEN (proof).siren || ':' || (proof).registry_role_kind END;
$$;

CREATE VIEW knowledge.lobbying_documented_candidate AS
WITH evidence AS MATERIALIZED (
    SELECT * FROM knowledge.lobbying_documented_association_candidates()
    UNION
    SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
), visible AS (
    SELECT ROW(proof.*)::knowledge.lobbying_documented_identity_link AS proof,
           count(*) OVER (PARTITION BY proof.canonical_id, proof.alias_id) AS pair_proofs
    FROM evidence AS proof
    WHERE proof.canonical_id <> proof.alias_id
      AND read_model.lobbying_documented_proof_visible(ROW(proof.*)::knowledge.lobbying_documented_identity_link)
), distinct_pairs AS MATERIALIZED (
    SELECT proof, knowledge.lobbying_documentary_competition_scope(proof) AS competition_scope FROM visible
    WHERE pair_proofs = 1 AND NOT EXISTS (
        SELECT FROM visible AS duplicate
        WHERE duplicate.pair_proofs > 1 AND (
            (duplicate.proof).alias_id = (visible.proof).alias_id OR (
                (duplicate.proof).canonical_id = (visible.proof).canonical_id AND
                knowledge.lobbying_documentary_competition_scope(duplicate.proof) =
                    knowledge.lobbying_documentary_competition_scope(visible.proof)
            )
        )
    )
), incoming AS MATERIALIZED (
    SELECT coalesce(array_agg(proof), '{}') AS proofs FROM distinct_pairs
), allowed AS MATERIALIZED (
    SELECT proof, competition_scope FROM distinct_pairs CROSS JOIN incoming
    WHERE NOT read_model.documentary_exclusion_applies((proof).canonical_id, (proof).alias_id, incoming.proofs)
)
SELECT (candidate.proof).*, candidate.proof AS evidence, candidate.competition_scope
FROM allowed AS candidate
WHERE (candidate.proof).cabinet_decision_observation_id IS NULL
   OR EXISTS (
       SELECT FROM knowledge.identity_evidence AS publisher
       WHERE publisher.observation_id = (candidate.proof).publisher_person_observation_id
         AND publisher.entity_id = (candidate.proof).canonical_id
   ) OR EXISTS (
       SELECT FROM allowed AS companion
       WHERE ((companion.proof).canonical_id, (companion.proof).cabinet_decision_observation_id,
              (companion.proof).registry_position_observation_id) =
             ((candidate.proof).canonical_id, (candidate.proof).cabinet_decision_observation_id, (candidate.proof).registry_position_observation_id)
         AND (companion.proof).alias_id <> (candidate.proof).alias_id
   );

WITH current_proofs AS MATERIALIZED (
    SELECT proof.evidence AS proof, proof.competition_scope,
           proof.canonical_id, proof.alias_id, count(*) OVER (PARTITION BY proof.alias_id) AS alias_matches,
           count(*) OVER (PARTITION BY proof.canonical_id, proof.competition_scope) AS scope_matches
    FROM knowledge.lobbying_documented_candidate AS proof
), legacy AS MATERIALIZED (
    SELECT link AS proof, link.canonical_id, link.alias_id, link.canonical_observation_id, link.alias_observation_id,
           link.siren, knowledge.lobbying_documentary_competition_scope(link) AS competition_scope,
           CASE WHEN current_proof.canonical_id IS NOT NULL AND current_proof.alias_matches = 1
                AND (current_proof.competition_scope IS NULL OR current_proof.scope_matches = 1) AND NOT EXISTS (
               SELECT FROM current_proofs AS rival WHERE rival.canonical_id = link.alias_id OR rival.alias_id = link.canonical_id
           ) THEN 'confirmed' ELSE 'superseded' END AS state
    FROM knowledge.lobbying_documented_identity_link AS link
    LEFT JOIN current_proofs AS current_proof ON current_proof.proof = link
    WHERE link.canonical_id <> link.alias_id AND link.siren ~ '^[0-9]{9}$'
), backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, competition_scope, rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id, 'siren:' || siren, competition_scope,
           1, state, 'documented_lobbying_career'
    FROM legacy
    RETURNING claim_observation_id, decision_observation_id, state, method, rule_version
), transitions AS (
    INSERT INTO knowledge.identity_resolution_transition (
        claim_observation_id, decision_observation_id, current_state, method, rule_version
    )
    SELECT claim_observation_id, decision_observation_id, state, method, rule_version
    FROM backfilled
    RETURNING id, claim_observation_id, decision_observation_id
), archived AS (
    INSERT INTO knowledge.lobbying_documented_decision_evidence (transition_id, proof)
    SELECT transition.id, legacy.proof
    FROM legacy
    JOIN transitions AS transition ON (transition.claim_observation_id, transition.decision_observation_id) =
        (legacy.canonical_observation_id, legacy.alias_observation_id)
)
DELETE FROM knowledge.lobbying_documented_identity_link AS link
WHERE NOT EXISTS (
    SELECT FROM backfilled AS decision
    WHERE (decision.claim_observation_id, decision.decision_observation_id) =
          (link.canonical_observation_id, link.alias_observation_id) AND decision.state = 'confirmed'
);

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT link.* FROM knowledge.lobbying_documented_identity_link AS link
JOIN knowledge.identity_candidate AS decision
    ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
       (link.canonical_observation_id, link.alias_observation_id, link.canonical_id, link.alias_id)
JOIN LATERAL (
    SELECT event.id, event.current_state
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
          (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version)
    ORDER BY event.id DESC LIMIT 1
) AS transition ON transition.current_state = 'confirmed'
JOIN knowledge.lobbying_documented_decision_evidence AS evidence
    ON evidence.transition_id = transition.id AND evidence.proof = link
WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
  AND decision.state = 'confirmed' AND decision.reference_id = 'siren:' || link.siren
  AND read_model.lobbying_documented_proof_visible(link);

CREATE OR REPLACE FUNCTION read_model.has_complete_cabinet_identity_proof(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    proof knowledge.lobbying_documented_identity_link;
    cabinet_subject uuid;
BEGIN
    SELECT link.* INTO proof
    FROM read_model.lobbying_documented_identity_proof AS link
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias) AND link.cabinet_decision_observation_id IS NOT NULL;
    IF NOT FOUND OR read_model.identity_link_excluded(canonical, alias) THEN
        RETURN false;
    END IF;

    SELECT decision.subject_id INTO cabinet_subject
    FROM read_model.nominal_decision AS decision WHERE decision.observation_id = proof.cabinet_decision_observation_id;
    IF read_model.cabinet_appointment_anchor(cabinet_subject) IS DISTINCT FROM canonical THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT FROM knowledge.identity_evidence AS publisher
        WHERE (publisher.observation_id, publisher.entity_id) = (proof.publisher_person_observation_id, canonical)
    ) OR EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS companion
        WHERE companion.canonical_id = canonical AND companion.alias_id <> alias
          AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
          AND companion.registry_position_observation_id = proof.registry_position_observation_id
          AND NOT read_model.identity_link_excluded(companion.canonical_id, companion.alias_id)
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
DECLARE
    registered record;
    requested record;
    anchor_id uuid;
BEGIN
    SELECT stored.kind, stored.source INTO registered FROM knowledge.identity AS stored WHERE stored.id = requested_id;
    IF NOT FOUND THEN
        RETURN;
    END IF;
    IF registered.kind <> 'organization' AND registered.source NOT IN ('documented-transitions', 'lobbying') THEN
        RETURN QUERY SELECT * FROM read_model.resolve_graph_node(requested_id);
        RETURN;
    END IF;

    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF registered.kind = 'organization' THEN
        anchor_id := read_model.documented_graph_organization_anchor(requested_id);
    ELSE
        SELECT proof.canonical_id INTO anchor_id
        FROM read_model.lobbying_documented_identity_proof AS proof
        WHERE proof.alias_id = requested_id AND CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL
            THEN read_model.has_complete_cabinet_identity_proof(proof.canonical_id, proof.alias_id)
            ELSE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id) END;
    END IF;
    IF anchor_id IS NOT NULL THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor_id LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;
    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;

CREATE FUNCTION knowledge.repair_graph_documentary_position_pairs() RETURNS void
LANGUAGE sql SET jit = off AS $$
    WITH desired AS MATERIALIZED (
        SELECT proof.canonical_id, proof.alias_id, lead.edge_id AS primary_edge_id, support.edge_id AS supporting_edge_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN support.to_id ELSE lead.to_id END AS organization_anchor_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN lead.to_id ELSE support.to_id END AS organization_alias_id
        FROM knowledge.lobbying_documented_identity_link AS proof
        JOIN read_model.graph_edge AS lead ON lead.fact_kind = 'position' AND lead.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.publisher_position_observation_id
            ELSE proof.archived_mandate_observation_id END
        JOIN read_model.graph_edge AS support ON support.fact_kind = 'position' AND support.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.registry_position_observation_id
            ELSE proof.former_position_observation_id END
        WHERE proof.registry_role_kind = 'registered_management' OR proof.registry_role_kind IS NULL
    ), deleted AS (
        DELETE FROM knowledge.graph_documentary_position_pair AS pair
        WHERE NOT EXISTS (SELECT FROM desired WHERE (desired.canonical_id, desired.alias_id) = (pair.canonical_id, pair.alias_id))
    )
    INSERT INTO knowledge.graph_documentary_position_pair AS pair
    SELECT * FROM desired
    ON CONFLICT (canonical_id, alias_id) DO UPDATE SET
        (primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id) =
        (EXCLUDED.primary_edge_id, EXCLUDED.supporting_edge_id, EXCLUDED.organization_anchor_id, EXCLUDED.organization_alias_id)
    WHERE pair IS DISTINCT FROM EXCLUDED;
$$;

DROP FUNCTION knowledge.refresh_lobbying_documented_identity_links() RESTRICT;
DROP FUNCTION knowledge.refresh_lobbying_documented_association_links() RESTRICT;
DROP FUNCTION knowledge.refresh_lobbying_documented_cabinet_links() RESTRICT;
