-- Write the introducing batch only when the document is inserted.
-- A later import can attest reuse without establishing when the bytes were first captured.
CREATE TABLE ingestion.document_batch_introduction (
    document_id bigint PRIMARY KEY REFERENCES ingestion.document (id),
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id)
);

-- Historical batches predate recording this distinction.
ALTER TABLE ingestion.batch ADD COLUMN reused_main_document boolean;

CREATE VIEW knowledge.identity_first_confirmation_observations AS
WITH first_confirmations AS MATERIALIZED (
    SELECT transition_id, claim_observation_id, decision_observation_id
    FROM knowledge.identity_first_confirmation
)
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
]) AS input(observation_id);

CREATE VIEW knowledge.identity_first_confirmation_linked_documents AS
SELECT DISTINCT input.transition_id, document.id AS document_id,
       introduction.batch_id AS introducing_batch_id
FROM knowledge.identity_first_confirmation_observations AS input
JOIN ingestion.observation AS observation ON observation.id = input.observation_id
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = observation.id
CROSS JOIN LATERAL (VALUES (linked.document_id, true), (batch.document_id, batch.reused_main_document))
    AS document(id, linked_or_reused)
LEFT JOIN ingestion.document_batch_introduction AS introduction ON introduction.document_id = document.id
-- A reused main document can supply context even when the observation has its own attachment.
WHERE document.id IS NOT NULL AND (document.linked_or_reused OR introduction.batch_id <> batch.id);

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_batches AS
WITH input_batches AS (
    SELECT inputs.transition_id, observation.batch_id
    FROM knowledge.identity_first_confirmation_observations AS inputs
    JOIN ingestion.observation AS observation ON observation.id = inputs.observation_id
    UNION
    SELECT input.transition_id, input.introducing_batch_id
    FROM knowledge.identity_first_confirmation_linked_documents AS input
    WHERE input.introducing_batch_id IS NOT NULL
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

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_documents AS
WITH parliamentary_archives AS (
    SELECT DISTINCT first.transition_id, input.document_id
    FROM knowledge.identity_first_confirmation AS first
    LEFT JOIN knowledge.hatvp_parliament_decision_evidence AS proof USING (transition_id)
    -- Older confirmations may lack the archived catalogue edition or the entire proof.
    CROSS JOIN LATERAL (VALUES (proof.xml_document_id), (proof.index_document_id)) AS input(document_id)
    WHERE first.method = 'exact_hatvp_parliament_declaration'
)
SELECT archive.transition_id, archive.document_id,
       document.introduction_origin AS execution_origin,
       document.introduction_origin = 'manual_import' AS operator_input
FROM parliamentary_archives AS archive
LEFT JOIN ingestion.document AS document ON document.id = archive.document_id
UNION ALL
SELECT input.transition_id, input.document_id, introduction.execution_origin,
       CASE
           WHEN introduction.execution_origin IN ('manual_import', 'cli_enrichment') THEN true
           WHEN introduction.execution_origin IN ('scheduled_collection', 'worker_enrichment') THEN false
       END AS operator_input
FROM knowledge.identity_first_confirmation_linked_documents AS input
LEFT JOIN ingestion.batch_origin AS introduction
    ON introduction.batch_id = input.introducing_batch_id AND introduction.introduced;
