-- Additional pieces of the same identity decision, retained with its exact transition.
CREATE TABLE knowledge.lobbying_mobility_decision_evidence (
    transition_id bigint PRIMARY KEY REFERENCES knowledge.lobbying_documented_decision_evidence (transition_id),
    planned_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    planned_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    legal_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id)
);

CREATE OR REPLACE VIEW knowledge.lobbying_documented_candidate AS
WITH evidence AS MATERIALIZED (
    SELECT ROW(previous.*)::knowledge.lobbying_documented_identity_link AS proof,
           NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id
    FROM (
        SELECT * FROM knowledge.lobbying_documented_association_candidates()
        UNION
        SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
    ) AS previous
    WHERE read_model.lobbying_documented_proof_visible(ROW(previous.*)::knowledge.lobbying_documented_identity_link)
    UNION ALL
    SELECT recent.* FROM knowledge.lobbying_recent_mobility_candidates() AS recent
), visible AS (
    SELECT evidence.*, count(*) OVER (PARTITION BY (proof).canonical_id, (proof).alias_id) AS pair_proofs
    FROM evidence
    WHERE (proof).canonical_id <> (proof).alias_id
), distinct_pairs AS MATERIALIZED (
    SELECT visible.*, knowledge.lobbying_documentary_competition_scope(proof) AS competition_scope FROM visible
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
    SELECT distinct_pairs.* FROM distinct_pairs CROSS JOIN incoming
    WHERE NOT read_model.documentary_exclusion_applies((proof).canonical_id, (proof).alias_id, incoming.proofs)
)
SELECT (candidate.proof).*, candidate.proof AS evidence, candidate.competition_scope,
       candidate.planned_position_observation_id, candidate.planned_organization_observation_id,
       candidate.legal_organization_observation_id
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
         AND (candidate.planned_position_observation_id IS NULL OR (
             companion.planned_position_observation_id = candidate.planned_position_observation_id AND
             ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
             ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
         ))
   );

-- Check the archived pieces directly; candidate discovery runs in the projector.
CREATE FUNCTION read_model.lobbying_mobility_proof_visible(
    link knowledge.lobbying_documented_identity_link, mobility knowledge.lobbying_mobility_decision_evidence)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT knowledge.lobbying_recent_mobility_intent_is_current(
        link.former_position_observation_id, mobility.planned_position_observation_id,
        mobility.planned_organization_observation_id)
    AND NOT EXISTS (
        SELECT FROM unnest(ARRAY[link.canonical_observation_id, link.alias_observation_id,
            link.publisher_person_observation_id, link.publisher_organization_observation_id,
            link.registry_organization_observation_id, link.publisher_position_observation_id,
            link.registry_position_observation_id, link.former_position_observation_id,
            mobility.legal_organization_observation_id]) AS piece(id)
        WHERE NOT EXISTS (
            SELECT FROM ingestion.public_observation AS current
            JOIN ingestion.batch AS batch ON batch.id = current.batch_id
            WHERE current.id = piece.id AND read_model.career_edition_is_current(batch.source, batch.revision)
        )
    )
    AND EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence AS appointment
        WHERE (appointment.claim_observation_id, appointment.decision_observation_id, appointment.canonical_id) =
              (link.former_position_observation_id, link.cabinet_decision_observation_id, link.canonical_id)
          AND read_model.search_identity_is_current(appointment.alias_id)
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer
              WHERE issuer.observation_id = appointment.decision_observation_id
          )
    )
    AND EXISTS (
        SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS registry
        WHERE (registry.canonical_observation_id, registry.alias_observation_id, registry.siren) =
              (mobility.legal_organization_observation_id, link.registry_organization_observation_id, link.siren)
    );
$$;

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
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
  AND decision.state = 'confirmed' AND decision.reference_id = 'siren:' || link.siren
  AND CASE WHEN mobility.transition_id IS NULL THEN read_model.lobbying_documented_proof_visible(link)
      ELSE read_model.lobbying_mobility_proof_visible(link, mobility)
  END;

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
        JOIN knowledge.position AS registry ON registry.observation_id = companion.registry_position_observation_id
        WHERE companion.canonical_id = canonical AND companion.alias_id <> alias
          AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
          AND companion.registry_position_observation_id = proof.registry_position_observation_id
          AND registry.person_id IN (alias, companion.alias_id)
          AND NOT read_model.identity_link_excluded(companion.canonical_id, companion.alias_id)
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
LEFT JOIN LATERAL (
    SELECT mobility.legal_organization_observation_id
    FROM (
        SELECT event.id FROM knowledge.identity_resolution_transition AS event
        WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
              (proof.canonical_observation_id, proof.alias_observation_id, 'documented_lobbying_career', 1)
        ORDER BY event.id DESC LIMIT 1
    ) AS transition
    JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
) AS recent ON true
CROSS JOIN LATERAL (VALUES
    (1, CASE WHEN proof.registry_role_kind = 'lobbying_representative' THEN 'lobbying_registry_representation'
             ELSE 'lobbying_registry_management' END, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_report_role' ELSE 'publisher_management' END, proof.publisher_position_observation_id),
    (4, CASE WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_organization'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_registry_siren' ELSE 'publisher_siren' END, proof.publisher_organization_observation_id),
    (5, CASE WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_actor'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_mobility_opinion' ELSE 'publisher_biography' END, proof.publisher_person_observation_id),
    (6, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'former_ministerial_cabinet'
             WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id),
    (9, 'appointment', proof.cabinet_decision_observation_id),
    (10, 'cabinet_registry_siren', recent.legal_organization_observation_id),
    (11, 'appointment_issuer', CASE WHEN recent.legal_organization_observation_id IS NOT NULL
                                   THEN proof.cabinet_decision_observation_id END)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;
