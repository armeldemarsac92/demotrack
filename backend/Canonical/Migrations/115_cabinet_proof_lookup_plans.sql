-- Reuse indexed lookup plans across aliases within the same graph read.
ALTER FUNCTION read_model.resolve_graph_node(uuid) SET jit = off;
ALTER FUNCTION read_model.resolve_graph_node(uuid) SET plan_cache_mode = force_generic_plan;
ALTER FUNCTION read_model.graph_members(uuid) SET jit = off;
ALTER FUNCTION read_model.graph_members(uuid) SET plan_cache_mode = force_generic_plan;

-- Keep visibility checks for the archived pieces behind a point lookup.
CREATE OR REPLACE FUNCTION read_model.lobbying_mobility_proof_visible(
    link knowledge.lobbying_documented_identity_link, mobility knowledge.lobbying_mobility_decision_evidence)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN knowledge.lobbying_recent_mobility_intent_is_current(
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
END;
$$;
