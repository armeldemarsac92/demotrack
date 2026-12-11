-- Bind auxiliary evidence to the historical transition before attributing its acquisition.
-- A matching archive does not establish that every decision dependency was captured.
CREATE VIEW knowledge.identity_first_confirmation_parliamentary_archive AS
SELECT proof.transition_id, proof.reference_id, proof.declaration_observation_id,
       proof.xml_document_id, proof.index_document_id
FROM knowledge.identity_first_confirmation AS first
JOIN knowledge.hatvp_parliament_decision_evidence AS proof
    ON (proof.transition_id, proof.method, proof.rule_version,
        proof.canonical_observation_id, proof.alias_observation_id)
       = (first.transition_id, first.method, first.rule_version,
          first.claim_observation_id, first.decision_observation_id);

CREATE VIEW knowledge.identity_first_confirmation_matching_archive AS
WITH firsts AS MATERIALIZED (
    SELECT first.transition_id, transition.proof_fingerprint
    FROM knowledge.identity_first_confirmation AS first
    JOIN knowledge.identity_resolution_transition AS transition ON transition.id = first.transition_id
    WHERE transition.proof_fingerprint IS NOT NULL
      AND first.method IN ('exact_hatvp_parliament_declaration', 'government_appointment',
                           'senate_biography_mandates', 'documented_lobbying_career')
), archived AS (
    SELECT proof.transition_id,
           knowledge.identity_proof_fingerprint(jsonb_agg(DISTINCT support.item ORDER BY support.item)) AS fingerprint
    FROM firsts
    JOIN knowledge.identity_first_confirmation_parliamentary_archive AS proof USING (transition_id)
    CROSS JOIN LATERAL (
        SELECT knowledge.hatvp_parliament_identity_proof_item(
            proof.reference_id, proof.declaration_observation_id, proof.xml_document_id, proof.index_document_id) AS item
    ) AS support
    GROUP BY proof.transition_id
    HAVING bool_and(proof.index_document_id IS NOT NULL)
    UNION ALL
    SELECT proof.transition_id,
           knowledge.identity_proof_fingerprint(jsonb_agg(DISTINCT support.item ORDER BY support.item))
    FROM firsts
    JOIN knowledge.government_identity_decision_evidence AS proof USING (transition_id)
    CROSS JOIN LATERAL (
        SELECT knowledge.government_identity_proof_item(
            proof.jorf_observation_id, proof.hatvp_observation_id, proof.jorf_id, proof.reference_id,
            proof.official_reference, proof.starts_on, proof.uses_signature) AS item
    ) AS support
    GROUP BY proof.transition_id
    UNION ALL
    SELECT proof.transition_id, knowledge.senate_biography_proof_fingerprint(
        proof.senate_batch_id, proof.biography_batch_id, proof.senate_organization_observation_id,
        proof.biography_organization_observation_id, proof.biography_position_observation_id,
        proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids)
    FROM firsts
    JOIN knowledge.senate_biography_decision_evidence AS proof USING (transition_id)
    UNION ALL
    SELECT proof.transition_id, knowledge.lobbying_identity_proof_fingerprint(
        proof.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
        mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id)
    FROM firsts
    JOIN knowledge.lobbying_documented_decision_evidence AS proof USING (transition_id)
    LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility USING (transition_id)
)
SELECT firsts.transition_id
FROM firsts JOIN archived USING (transition_id)
WHERE archived.fingerprint = firsts.proof_fingerprint;

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_observations AS
WITH first_confirmations AS MATERIALIZED (
    SELECT transition_id, claim_observation_id, decision_observation_id
    FROM knowledge.identity_first_confirmation
), matching_archive AS MATERIALIZED (
    SELECT transition_id FROM knowledge.identity_first_confirmation_matching_archive
)
SELECT first.transition_id, input.observation_id
FROM first_confirmations AS first
CROSS JOIN LATERAL unnest(ARRAY[first.claim_observation_id, first.decision_observation_id]) AS input(observation_id)
UNION ALL
-- The XML and index documents have no observation IDs in the archived proof.
SELECT proof.transition_id, proof.declaration_observation_id
FROM matching_archive AS first
JOIN knowledge.identity_first_confirmation_parliamentary_archive AS proof USING (transition_id)
UNION ALL
SELECT proof.transition_id, input.observation_id
FROM matching_archive AS first
JOIN knowledge.government_identity_decision_evidence AS proof USING (transition_id)
CROSS JOIN LATERAL unnest(ARRAY[proof.jorf_observation_id, proof.hatvp_observation_id]) AS input(observation_id)
UNION ALL
SELECT proof.transition_id, input.observation_id
FROM matching_archive AS first
JOIN knowledge.senate_biography_decision_evidence AS proof USING (transition_id)
CROSS JOIN LATERAL unnest(ARRAY[
    proof.senate_organization_observation_id, proof.biography_organization_observation_id,
    proof.biography_position_observation_id
] || proof.mandate_observation_ids) AS input(observation_id)
UNION ALL
SELECT evidence.transition_id, input.observation_id
FROM matching_archive AS first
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

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_documents AS
WITH parliamentary_archives AS (
    SELECT DISTINCT proof.transition_id, input.document_id
    FROM knowledge.identity_first_confirmation_parliamentary_archive AS proof
    JOIN knowledge.identity_first_confirmation_matching_archive USING (transition_id)
    CROSS JOIN LATERAL (VALUES (proof.xml_document_id), (proof.index_document_id)) AS input(document_id)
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
    ON introduction.batch_id = input.introducing_batch_id AND introduction.introduced
UNION ALL
SELECT first.transition_id, NULL::bigint, NULL::text, NULL::boolean
FROM knowledge.identity_first_confirmation AS first
WHERE first.method IN ('exact_hatvp_parliament_declaration', 'government_appointment',
                       'senate_biography_mandates', 'documented_lobbying_career')
  AND NOT EXISTS (
      SELECT FROM knowledge.identity_first_confirmation_matching_archive AS archive
      WHERE archive.transition_id = first.transition_id
  );

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_provenance AS
WITH input_origins AS (
    SELECT transition_id,
           bool_or(operator_input IS TRUE) AS has_operator_input,
           bool_or(operator_input IS NULL) AS has_unknown_input_origin,
           bool_or(operator_admission) AS has_operator_admission,
           bool_or(untracked_admission) AS has_untracked_admission
    FROM (
        SELECT batches.transition_id, batches.operator_input,
               batches.execution_origin = 'worker_enrichment' AND admission.operator_input IS TRUE AS operator_admission,
               batches.execution_origin = 'worker_enrichment' AND admission.operator_input IS NULL AS untracked_admission
        FROM knowledge.identity_first_confirmation_batches AS batches
        LEFT JOIN knowledge.enrichment_batch_operator_input AS admission USING (batch_id)
        UNION ALL
        SELECT transition_id, operator_input, false, false FROM knowledge.identity_first_confirmation_documents
    ) AS recorded
    GROUP BY transition_id
), recorded_provenance AS (
    SELECT first.transition_id, first.method, first.origin, first.triggering_source, first.triggering_batch_origin,
           transition.proof_collection_origin,
           coalesce(inputs.has_operator_input, false) AS has_operator_input,
           coalesce(inputs.has_unknown_input_origin, true) AS has_unknown_input_origin,
           (first.origin IS DISTINCT FROM 'manual_proof_publication' AND
            ((first.origin = 'observation_batch' AND
                  first.triggering_batch_origin IN ('scheduled_collection', 'worker_enrichment')) OR
              transition.proof_collection_origin = 'scheduled_collection')) IS TRUE AS automatic_trigger,
           ((first.triggering_batch_origin = 'worker_enrichment' AND trigger_admission.operator_input IS NULL) OR
            inputs.has_untracked_admission) IS TRUE AS has_untracked_enrichment_admission,
           (first.triggering_batch_origin IN ('manual_import', 'cli_enrichment') OR
            first.origin = 'manual_proof_publication' OR transition.proof_collection_origin = 'manual_import' OR
            inputs.has_operator_input OR inputs.has_operator_admission OR
            (first.triggering_batch_origin = 'worker_enrichment' AND trigger_admission.operator_input IS TRUE))
               IS TRUE AS operator_involved,
           -- Exact identifier adapters attest one observation per endpoint.
           -- The parliamentary rule also depends on the archived declaration, XML and catalogue.
           (EXISTS (
               SELECT FROM knowledge.exact_identity_adapter AS anchor
               JOIN knowledge.exact_identity_adapter AS alias USING (method, rule_version)
               JOIN ingestion.observation AS claim ON claim.id = first.claim_observation_id
               JOIN ingestion.batch AS claim_batch ON claim_batch.id = claim.batch_id AND claim_batch.source = anchor.source
               JOIN ingestion.observation AS decision ON decision.id = first.decision_observation_id
               JOIN ingestion.batch AS decision_batch ON decision_batch.id = decision.batch_id AND decision_batch.source = alias.source
               WHERE (anchor.method, anchor.rule_version) = (first.method, first.rule_version)
                 AND anchor.is_anchor AND NOT alias.is_anchor
           ) OR
           (first.method, first.rule_version) = ('exact_hatvp_parliament_declaration', 1)
               AND archive.transition_id IS NOT NULL) IS TRUE AS verified_input_set
    FROM knowledge.identity_first_confirmation AS first
    JOIN knowledge.identity_resolution_transition AS transition ON transition.id = first.transition_id
    LEFT JOIN events.event_journal AS triggered ON triggered.event_id = first.source_event_id
        AND triggered.event_type = 'observation_batch_accepted'
    LEFT JOIN knowledge.enrichment_batch_operator_input AS trigger_admission ON trigger_admission.batch_id = triggered.import_id
    LEFT JOIN input_origins AS inputs USING (transition_id)
    LEFT JOIN knowledge.identity_first_confirmation_matching_archive AS archive USING (transition_id)
)
SELECT recorded.*,
       CASE
           WHEN operator_involved THEN 'operator_assisted'
           WHEN automatic_trigger AND verified_input_set AND NOT has_unknown_input_origin
               AND NOT has_untracked_enrichment_admission
               -- A batch can use XML checked by an operator even when its bytes were first captured by the worker.
               AND (method <> 'exact_hatvp_parliament_declaration' OR proof_collection_origin = 'scheduled_collection')
               THEN 'documented_automatic'
           WHEN NOT automatic_trigger AND origin IN ('batch_rebuild', 'withdrawal', 'startup_recheck',
                                                       'rebuild_repair', 'identity_exclusion') THEN 'reassessment'
           ELSE 'undetermined'
       END AS discovery_origin
FROM recorded_provenance AS recorded;
