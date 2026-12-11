-- Use the same lock order as the identity projector and earlier upgrades.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE VIEW knowledge.lobbying_confirmed_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       evidence.proof, transition.id AS transition_id, transition.proof_fingerprint
FROM knowledge.identity_candidate AS decision
CROSS JOIN LATERAL (
    SELECT event.id, event.current_state, event.proof_fingerprint
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
          (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version)
    ORDER BY event.id DESC LIMIT 1
) AS transition
JOIN knowledge.lobbying_documented_decision_evidence AS evidence
    ON evidence.transition_id = transition.id
    AND ((evidence.proof).canonical_observation_id, (evidence.proof).alias_observation_id,
         (evidence.proof).canonical_id, (evidence.proof).alias_id) =
        (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id)
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
  AND decision.state = 'confirmed' AND transition.current_state = 'confirmed'
  AND decision.reference_id = 'siren:' || (evidence.proof).siren
  AND transition.proof_fingerprint = knowledge.lobbying_identity_proof_fingerprint(
      evidence.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
      mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id);

CREATE VIEW knowledge.lobbying_confirmed_identity_pair AS
SELECT (decision.proof).* FROM knowledge.lobbying_confirmed_decision_evidence AS decision;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT (decision.proof).*
FROM knowledge.lobbying_confirmed_decision_evidence AS decision
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = decision.transition_id
WHERE CASE
    WHEN knowledge.is_lobbying_attested_employment((decision.proof).publisher_position_observation_id)
        THEN mobility.transition_id IS NULL AND read_model.lobbying_attested_employment_proof_visible(decision.proof)
    WHEN mobility.transition_id IS NULL THEN read_model.lobbying_documented_proof_visible(decision.proof)
    ELSE read_model.lobbying_mobility_proof_visible(decision.proof, mobility)
END;

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.state = 'confirmed'
UNION ALL
SELECT member.canonical_id, member.alias_id, 'government_appointment'
FROM knowledge.government_identity_member AS member
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link;

UPDATE knowledge.identity_publication_proof_adapter
SET direct_rule_version = 1
WHERE method = 'documented_lobbying_career';

DO $$
DECLARE
    reader regprocedure;
    original text;
    updated text;
BEGIN
    FOREACH reader IN ARRAY ARRAY[
        'read_model.career_pair(uuid,text,text,text,text,text,uuid,date,date)'::regprocedure,
        'read_model.search_careers(text,text,text,text,text,text,uuid,date,date,uuid,integer)'::regprocedure
    ] LOOP
        original := pg_get_functiondef(reader);
        updated := replace(original, 'knowledge.lobbying_documented_identity_link AS ',
            'knowledge.lobbying_confirmed_identity_pair AS ');
        IF updated = original THEN
            RAISE EXCEPTION 'Missing legacy lobbying pair in %', reader;
        END IF;
        EXECUTE updated;
    END LOOP;
END;
$$;

-- Documentary position pairs are reconciled from the current proof rather
-- than from the identity table kept for previous workers and its row type.
ALTER TABLE knowledge.graph_documentary_position_pair
    DROP CONSTRAINT graph_documentary_position_pair_canonical_id_alias_id_fkey,
    ADD FOREIGN KEY (canonical_id) REFERENCES knowledge.identity (id),
    ADD FOREIGN KEY (alias_id) REFERENCES knowledge.identity (id);

CREATE FUNCTION knowledge.reconcile_graph_documentary_position_pairs(affected_aliases uuid[]) RETURNS void
LANGUAGE sql SET jit = off AS $$
    WITH desired AS MATERIALIZED (
        SELECT proof.canonical_id, proof.alias_id, lead.edge_id AS primary_edge_id, support.edge_id AS supporting_edge_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN support.to_id ELSE lead.to_id END AS organization_anchor_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN lead.to_id ELSE support.to_id END AS organization_alias_id
        FROM knowledge.lobbying_confirmed_identity_pair AS proof
        JOIN read_model.graph_edge AS lead ON lead.fact_kind = 'position' AND lead.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.publisher_position_observation_id
            ELSE proof.archived_mandate_observation_id END
        JOIN read_model.graph_edge AS support ON support.fact_kind = 'position' AND support.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.registry_position_observation_id
            ELSE proof.former_position_observation_id END
        WHERE (affected_aliases IS NULL OR proof.alias_id = ANY(affected_aliases))
          AND ((proof.registry_role_kind = 'registered_management' AND proof.cabinet_decision_observation_id IS NULL)
               OR proof.registry_role_kind IS NULL)
    ), deleted AS (
        DELETE FROM knowledge.graph_documentary_position_pair AS pair
        WHERE (affected_aliases IS NULL OR pair.alias_id = ANY(affected_aliases))
          AND NOT EXISTS (SELECT FROM desired WHERE (desired.canonical_id, desired.alias_id) = (pair.canonical_id, pair.alias_id))
    )
    INSERT INTO knowledge.graph_documentary_position_pair AS pair
    SELECT * FROM desired
    ON CONFLICT (canonical_id, alias_id) DO UPDATE SET
        (primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id) =
        (EXCLUDED.primary_edge_id, EXCLUDED.supporting_edge_id, EXCLUDED.organization_anchor_id, EXCLUDED.organization_alias_id)
    WHERE pair IS DISTINCT FROM EXCLUDED;
$$;

CREATE OR REPLACE FUNCTION knowledge.repair_graph_documentary_position_pairs() RETURNS void
LANGUAGE sql SET jit = off AS $$
    SELECT knowledge.reconcile_graph_documentary_position_pairs(NULL);
$$;

CREATE OR REPLACE FUNCTION read_model.graph_documentary_position_pair_is_public(pair knowledge.graph_documentary_position_pair)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS proof
        JOIN read_model.graph_edge AS lead ON lead.edge_id = pair.primary_edge_id
        JOIN read_model.graph_edge AS support ON support.edge_id = pair.supporting_edge_id
        WHERE (proof.canonical_id, proof.alias_id) = (pair.canonical_id, pair.alias_id)
          AND NOT read_model.identity_link_excluded(pair.canonical_id, pair.alias_id)
          AND read_model.graph_edge_is_public(lead) AND read_model.graph_edge_is_public(support)
          AND (
              (proof.registry_role_kind = 'registered_management' AND proof.cabinet_decision_observation_id IS NULL
               AND (lead.observation_id, support.observation_id) =
                   (proof.publisher_position_observation_id, proof.registry_position_observation_id))
              OR (proof.registry_role_kind IS NULL AND (lead.observation_id, support.observation_id) =
                   (proof.archived_mandate_observation_id, proof.former_position_observation_id))
          )
          AND support.from_id = pair.alias_id
          AND (lead.from_id = pair.canonical_id OR EXISTS (
              SELECT FROM read_model.lobbying_documented_identity_proof AS publisher
              WHERE (publisher.canonical_id, publisher.alias_id) = (pair.canonical_id, lead.from_id)
                AND publisher.registry_role_kind IS NULL
                AND NOT read_model.identity_link_excluded(publisher.canonical_id, publisher.alias_id)
          ) OR EXISTS (
              SELECT FROM read_model.assemblee_identity_link_evidence AS parliament
              WHERE (parliament.canonical_id, parliament.alias_id) = (pair.canonical_id, lead.from_id)
                AND NOT read_model.identity_link_excluded(parliament.canonical_id, parliament.alias_id)
          ))
    );
END;
$$;

-- Older workers can still notify the same reconciler while using their copy.
CREATE OR REPLACE FUNCTION knowledge.project_graph_documentary_position_pairs() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM knowledge.reconcile_graph_documentary_position_pairs(ARRAY(SELECT DISTINCT alias_id FROM deleted_links));
    ELSE
        PERFORM knowledge.reconcile_graph_documentary_position_pairs(ARRAY(SELECT DISTINCT alias_id FROM inserted_links));
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER project_graph_documentary_position_pair_deletions
AFTER DELETE ON knowledge.lobbying_documented_identity_link
REFERENCING OLD TABLE AS deleted_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_graph_documentary_position_pairs();

DROP TRIGGER refresh_identity_publication_insert ON knowledge.lobbying_documented_identity_link;
DROP TRIGGER refresh_identity_publication_update ON knowledge.lobbying_documented_identity_link;
DROP TRIGGER refresh_identity_publication_delete ON knowledge.lobbying_documented_identity_link;

SELECT knowledge.refresh_identity_publication(ARRAY(
    SELECT subject_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('documented_lobbying_career', 1, 'confirmed')
    UNION
    SELECT alias_id FROM knowledge.identity_publication_link WHERE method = 'documented_lobbying_career'
));
SELECT knowledge.repair_graph_documentary_position_pairs();
