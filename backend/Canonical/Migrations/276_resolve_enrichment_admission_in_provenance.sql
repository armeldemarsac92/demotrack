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
), parliamentary_archives AS (
    SELECT proof.transition_id,
           knowledge.identity_proof_fingerprint(jsonb_agg(DISTINCT support.item ORDER BY support.item)) AS fingerprint
    FROM knowledge.hatvp_parliament_decision_evidence AS proof
    CROSS JOIN LATERAL (
        SELECT knowledge.hatvp_parliament_identity_proof_item(
            proof.reference_id, proof.declaration_observation_id, proof.xml_document_id, proof.index_document_id) AS item
    ) AS support
    GROUP BY proof.transition_id
    HAVING bool_and(support.item IS NOT NULL)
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
               AND archive.fingerprint = transition.proof_fingerprint) IS TRUE AS verified_input_set
    FROM knowledge.identity_first_confirmation AS first
    JOIN knowledge.identity_resolution_transition AS transition ON transition.id = first.transition_id
    LEFT JOIN events.event_journal AS triggered ON triggered.event_id = first.source_event_id
        AND triggered.event_type = 'observation_batch_accepted'
    LEFT JOIN knowledge.enrichment_batch_operator_input AS trigger_admission ON trigger_admission.batch_id = triggered.import_id
    LEFT JOIN input_origins AS inputs USING (transition_id)
    LEFT JOIN parliamentary_archives AS archive USING (transition_id)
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
