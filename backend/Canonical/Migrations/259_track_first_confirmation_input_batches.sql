CREATE VIEW knowledge.identity_first_confirmation_batches AS
WITH first_confirmations AS MATERIALIZED (
    SELECT transition_id, claim_observation_id, decision_observation_id
    FROM knowledge.identity_first_confirmation
), inputs AS (
    SELECT first.transition_id, input.observation_id
    FROM first_confirmations AS first
    CROSS JOIN LATERAL unnest(ARRAY[first.claim_observation_id, first.decision_observation_id]) AS input(observation_id)
    UNION ALL
    -- The XML and index documents have no observation IDs in the archived proof.
    SELECT proof.transition_id, proof.declaration_observation_id
    FROM first_confirmations AS first
    JOIN knowledge.hatvp_parliament_decision_evidence AS proof USING (transition_id)
    UNION ALL
    SELECT proof.transition_id, input.observation_id
    FROM first_confirmations AS first
    JOIN knowledge.government_identity_decision_evidence AS proof USING (transition_id)
    CROSS JOIN LATERAL unnest(ARRAY[proof.jorf_observation_id, proof.hatvp_observation_id]) AS input(observation_id)
    UNION ALL
    SELECT proof.transition_id, input.observation_id
    FROM first_confirmations AS first
    JOIN knowledge.senate_biography_decision_evidence AS proof USING (transition_id)
    CROSS JOIN LATERAL unnest(ARRAY[
        proof.senate_organization_observation_id, proof.biography_organization_observation_id,
        proof.biography_position_observation_id
    ] || proof.mandate_observation_ids) AS input(observation_id)
    UNION ALL
    SELECT evidence.transition_id, input.observation_id
    FROM first_confirmations AS first
    JOIN knowledge.lobbying_documented_decision_evidence AS evidence USING (transition_id)
    LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility USING (transition_id)
    CROSS JOIN LATERAL unnest(ARRAY[
        (evidence.proof).publisher_organization_observation_id, (evidence.proof).registry_organization_observation_id,
        (evidence.proof).publisher_position_observation_id, (evidence.proof).registry_position_observation_id,
        (evidence.proof).former_position_observation_id, (evidence.proof).publisher_person_observation_id,
        (evidence.proof).archived_mandate_observation_id, (evidence.proof).cabinet_decision_observation_id,
        mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
        mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id
    ]) AS input(observation_id)
), input_batches AS (
    SELECT DISTINCT inputs.transition_id, observation.batch_id
    FROM inputs
    JOIN ingestion.observation AS observation ON observation.id = inputs.observation_id
), origins AS (
    SELECT inputs.transition_id, batch.id AS batch_id, batch.source, batch.document_id,
           coalesce(introduction.execution_origin, CASE
               WHEN batch.source IN ('biographies', 'documented-transitions', 'wikidata') THEN 'historical_manual_selection'
           END) AS execution_origin
    FROM input_batches AS inputs
    JOIN ingestion.batch AS batch ON batch.id = inputs.batch_id
    LEFT JOIN ingestion.batch_origin AS introduction ON introduction.batch_id = batch.id AND introduction.introduced
)
SELECT origin.transition_id, origin.batch_id, origin.source, origin.execution_origin,
       CASE
           WHEN origin.execution_origin IN ('manual_import', 'cli_enrichment', 'historical_manual_selection') THEN true
           WHEN capture.id IS NOT NULL THEN hearing.mode = 'manual'
           WHEN origin.execution_origin IN ('scheduled_collection', 'worker_enrichment') THEN false
       END AS operator_input
FROM origins AS origin
-- Earlier workers could label a manually selected Senate annex as scheduled.
-- A later check of unchanged content can add a mode. Attribute the original capture
-- only when its collection timestamp belongs to exactly one recorded mode.
LEFT JOIN ingestion.document AS capture ON capture.id = origin.document_id
    AND (origin.source, origin.execution_origin) = ('senat-hearings', 'scheduled_collection')
LEFT JOIN LATERAL (
    SELECT min(collection.mode) AS mode
    FROM ingestion.senate_hearing_collection AS collection
    WHERE collection.batch_id = origin.batch_id
      AND capture.collected_at BETWEEN collection.first_checked_at AND collection.last_checked_at
    HAVING count(*) = 1
) AS hearing ON true;
