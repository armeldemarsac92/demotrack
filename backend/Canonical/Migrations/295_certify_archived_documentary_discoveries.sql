CREATE FUNCTION knowledge.documentary_admission_includes(requested_batch uuid, required_observations bigint[])
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.batch_documentary_admission AS admission
        JOIN events.event_journal AS anchor ON anchor.event_id = admission.anchor_event_id
        CROSS JOIN LATERAL jsonb_array_elements(admission.proof_groups) AS proof(observations)
        WHERE admission.batch_id = $1 AND anchor.event_type = 'observation_batch_accepted'
          AND proof.observations @> to_jsonb($2)
          AND EXISTS (
              SELECT FROM jsonb_array_elements_text(proof.observations) AS witness(observation_id)
              JOIN ingestion.observation AS observed ON observed.id = witness.observation_id::bigint
              WHERE observed.batch_id = anchor.import_id
          )
    );
$$;

-- A companion may have an older first confirmation. Compare the transitions
-- written by the initial publisher delivery, before its canonical receipt.
CREATE VIEW knowledge.identity_confirmation_employer_archive AS
SELECT transition.id AS transition_id, transition.source_event_id,
       evidence.proof, registry_person.registry_person_observation_id,
       mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
       mobility.legal_organization_observation_id,
       publisher_batch.id AS publisher_batch_id, legal_batch.id AS legal_batch_id,
       dependencies.supporting_transition_ids
FROM knowledge.lobbying_documented_decision_evidence AS evidence
JOIN knowledge.identity_resolution_transition AS transition ON transition.id = evidence.transition_id
JOIN knowledge.lobbying_mobility_decision_evidence AS mobility USING (transition_id)
JOIN knowledge.lobbying_employer_registry_person_evidence AS registry_person
    ON registry_person.transition_id = evidence.transition_id
    AND registry_person.registry_person_observation_id = knowledge.lobbying_employer_registry_person(evidence.proof)
JOIN knowledge.identity_evidence AS claimant ON (claimant.observation_id, claimant.entity_id) =
    (evidence.canonical_observation_id, (evidence.proof).canonical_id)
JOIN knowledge.identity_evidence AS alias ON (alias.observation_id, alias.entity_id) =
    (evidence.alias_observation_id, (evidence.proof).alias_id)
JOIN ingestion.position_observation AS publisher_role
    ON publisher_role.observation_id = (evidence.proof).publisher_position_observation_id
JOIN ingestion.batch AS publisher_batch ON (publisher_batch.id, publisher_batch.source) =
    (publisher_role.batch_id, 'employer-affiliation')
JOIN LATERAL knowledge.documentary_projection_input(publisher_batch.id) AS delivery
    ON delivery.event_id = transition.source_event_id AND transition.occurred_at <= delivery.received_at
JOIN ingestion.person_observation AS publisher_person
    ON (publisher_person.observation_id, publisher_person.batch_id, publisher_person.source_entity_id) =
       ((evidence.proof).publisher_person_observation_id, publisher_role.batch_id, publisher_role.person_key)
JOIN ingestion.organization_observation AS publisher
    ON (publisher.observation_id, publisher.batch_id, publisher.source_entity_id) =
       ((evidence.proof).publisher_organization_observation_id, publisher_role.batch_id, publisher_role.organization_key)
JOIN ingestion.organization_observation AS registry ON registry.observation_id = (evidence.proof).registry_organization_observation_id
JOIN ingestion.organization_observation AS legal ON legal.observation_id = mobility.legal_organization_observation_id
JOIN ingestion.batch AS legal_batch ON (legal_batch.id, legal_batch.source, legal_batch.publication_scope) =
    (legal.batch_id, 'entreprises', (evidence.proof).siren)
JOIN ingestion.legal_unit_observation AS checked ON (checked.batch_id, checked.siren, checked.outcome) =
    (legal.batch_id, (evidence.proof).siren, 'checked')
JOIN ingestion.person_observation AS canonical ON canonical.observation_id = (evidence.proof).canonical_observation_id
JOIN ingestion.position_observation AS planned
    ON (planned.observation_id, planned.batch_id, planned.person_key) =
       (mobility.planned_position_observation_id, canonical.batch_id, canonical.source_entity_id)
JOIN ingestion.organization_observation AS planned_employer
    ON (planned_employer.observation_id, planned_employer.batch_id, planned_employer.source_entity_id) =
       (mobility.planned_organization_observation_id, planned.batch_id, planned.organization_key)
CROSS JOIN LATERAL (
    SELECT array_agg(support.id ORDER BY support.id) AS supporting_transition_ids
    FROM knowledge.identity_resolution_dependency AS dependency
    JOIN knowledge.identity_resolution_transition AS support ON support.id = dependency.supporting_transition_id
    LEFT JOIN knowledge.identity_confirmation_nominal_cabinet_archive AS cabinet ON cabinet.transition_id = support.id
    WHERE dependency.transition_id = transition.id
    HAVING count(*) = 2 AND bool_and(support.current_state = 'confirmed')
       AND count(*) FILTER (WHERE
           (cabinet.claim_observation_id, cabinet.decision_observation_id, cabinet.hatvp_person_observation_id) =
           ((evidence.proof).former_position_observation_id, (evidence.proof).cabinet_decision_observation_id,
            (evidence.proof).canonical_observation_id)) = 1
       AND count(*) FILTER (WHERE (support.method, support.rule_version, support.claim_observation_id,
                                    support.decision_observation_id) =
           ('exact_legal_unit_siren', 1, legal.observation_id, registry.observation_id)) = 1
       AND NOT EXISTS (
           SELECT FROM knowledge.identity_resolution_dependency AS direct
           JOIN knowledge.identity_resolution_dependency AS indirect ON indirect.transition_id = direct.supporting_transition_id
           WHERE direct.transition_id = transition.id
       )
) AS dependencies
WHERE transition.current_state = 'confirmed' AND transition.origin = 'observation_batch'
  AND transition.proof_fingerprint = knowledge.lobbying_identity_proof_fingerprint(
      evidence.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
      mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id)
  AND (evidence.proof).archived_mandate_observation_id IS NULL AND mobility.branch_relationship_observation_id IS NULL
  AND publisher_role.position_kind = 'professional_affiliation' AND publisher_role.temporal_status = 'observed_current'
  AND planned.position_kind = 'professional_affiliation' AND planned.temporal_status = 'planned'
  AND legal.organization_kind = 'legal_unit' AND registry.organization_kind = 'registered_interest_organization'
  AND legal.invalid_siret IS NOT TRUE AND registry.invalid_siret IS NOT TRUE
  AND publisher.registry_identifiers = ARRAY['siren:' || (evidence.proof).siren]
  AND legal.registry_identifiers = publisher.registry_identifiers AND registry.registry_identifiers = publisher.registry_identifiers;

CREATE VIEW knowledge.identity_first_confirmation_documentary_checks AS
WITH targets AS MATERIALIZED (
    SELECT first.transition_id, first.method, first.source_event_id, first.occurred_at,
           publisher.batch_id AS publisher_batch_id
    FROM knowledge.identity_first_confirmation AS first
    LEFT JOIN knowledge.lobbying_documented_decision_evidence AS career USING (transition_id)
    LEFT JOIN ingestion.observation AS publisher ON publisher.id = (career.proof).publisher_position_observation_id
    LEFT JOIN ingestion.batch AS publication ON publication.id = publisher.batch_id
    WHERE first.origin = 'observation_batch'
      AND ((first.method, first.rule_version) = ('nominal_document', 2) AND EXISTS (
               SELECT FROM knowledge.nominal_cabinet_decision_evidence AS archive WHERE archive.transition_id = first.transition_id
           ) OR (first.method, first.rule_version, publication.source) = ('documented_lobbying_career', 1, 'employer-affiliation'))
), archives AS MATERIALIZED (
    SELECT target.*, companion.transition_id AS companion_transition_id,
           CASE WHEN target.method = 'nominal_document' THEN cabinet.transition_id IS NOT NULL AND NOT EXISTS (
               SELECT FROM knowledge.identity_resolution_dependency AS dependency WHERE dependency.transition_id = target.transition_id
           ) ELSE career.transition_id IS NOT NULL AND companion.transition_id IS NOT NULL END AS verified_input_set,
           CASE WHEN target.method = 'documented_lobbying_career' THEN
                coalesce(legal_input.execution_origin = 'worker_enrichment'
                    AND knowledge.documentary_admission_includes(career.publisher_batch_id,
                    ARRAY[career.planned_position_observation_id, (career.proof).registry_organization_observation_id,
                          (career.proof).registry_position_observation_id, career.legal_organization_observation_id])
                    AND knowledge.documentary_admission_includes(career.legal_batch_id,
                        ARRAY[career.planned_position_observation_id, (career.proof).registry_organization_observation_id,
                              (career.proof).registry_position_observation_id]), false) END AS verified_admission
    FROM targets AS target
    LEFT JOIN knowledge.identity_confirmation_nominal_cabinet_archive AS cabinet USING (transition_id)
    LEFT JOIN knowledge.identity_confirmation_matching_archive AS matching ON matching.transition_id = target.transition_id
        AND target.method = 'documented_lobbying_career'
    LEFT JOIN knowledge.identity_confirmation_employer_archive AS career ON career.transition_id = matching.transition_id
    LEFT JOIN LATERAL knowledge.documentary_projection_input(career.legal_batch_id) AS legal_input ON true
    LEFT JOIN LATERAL (
        SELECT min(other.transition_id) AS transition_id
        FROM knowledge.identity_confirmation_employer_archive AS other
        WHERE other.source_event_id = career.source_event_id AND other.transition_id <> career.transition_id
          AND other.supporting_transition_ids = career.supporting_transition_ids
          AND (other.planned_position_observation_id, other.planned_organization_observation_id,
               other.legal_organization_observation_id, other.registry_person_observation_id) =
              (career.planned_position_observation_id, career.planned_organization_observation_id,
               career.legal_organization_observation_id, career.registry_person_observation_id)
          AND to_jsonb(other.proof) - 'alias_id' - 'alias_observation_id' =
              to_jsonb(career.proof) - 'alias_id' - 'alias_observation_id'
          AND (other.proof).alias_id <> (career.proof).alias_id
          AND (other.proof).alias_observation_id <> (career.proof).alias_observation_id
        HAVING count(*) = 1
    ) AS companion ON true
), observed AS MATERIALIZED (
    SELECT DISTINCT target.transition_id, proof.observation_id, observation.batch_id
    FROM targets AS target
    JOIN knowledge.identity_first_confirmation_observations AS proof USING (transition_id)
    LEFT JOIN ingestion.observation AS observation ON observation.id = proof.observation_id
    WHERE proof.observation_id IS NOT NULL
), proof_path AS (
    SELECT path.root_transition_id, path.transition_id
    FROM knowledge.identity_first_confirmation_proof_path AS path
    JOIN targets AS target ON target.transition_id = path.root_transition_id
    UNION
    SELECT transition_id, companion_transition_id FROM archives WHERE companion_transition_id IS NOT NULL
), proof_events AS MATERIALIZED (
    SELECT path.root_transition_id AS transition_id, path.transition_id AS proof_transition_id,
           proof.origin, proof.proof_collection_origin, proof.source_event_id, proof.occurred_at,
           event.import_id AS batch_id,
           CASE WHEN (proof.method, proof.rule_version) = ('documented_lobbying_career', 1)
                THEN event.import_id = target.publisher_batch_id
                ELSE evidence.matches_batch END AS evidence_trigger
    FROM proof_path AS path
    JOIN targets AS target ON target.transition_id = path.root_transition_id
    JOIN knowledge.identity_resolution_transition AS proof ON proof.id = path.transition_id
    LEFT JOIN events.event_journal AS event ON event.event_id = proof.source_event_id
        AND event.event_type = 'observation_batch_accepted'
    LEFT JOIN knowledge.identity_confirmation_nominal_cabinet_archive AS cabinet ON cabinet.transition_id = proof.id
    CROSS JOIN LATERAL (
        SELECT EXISTS (
            SELECT FROM unnest(CASE
                WHEN cabinet.transition_id IS NOT NULL THEN ARRAY[cabinet.claim_observation_id, cabinet.decision_observation_id,
                    cabinet.hatvp_person_observation_id, cabinet.hatvp_cabinet_observation_id,
                    cabinet.jorf_person_observation_id, cabinet.catalogue_observation_id]
                WHEN (proof.method, proof.rule_version) = ('exact_legal_unit_siren', 1) THEN
                    ARRAY[proof.claim_observation_id, proof.decision_observation_id]
            END) AS witness(observation_id)
            JOIN ingestion.observation AS observed ON observed.id = witness.observation_id
            JOIN ingestion.batch AS batch ON batch.id = observed.batch_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = observed.id
            WHERE event.import_id = observed.batch_id OR EXISTS (
                SELECT FROM ingestion.document_batch_introduction AS introduced
                WHERE introduced.document_id IN (batch.document_id, linked.document_id)
                  AND introduced.batch_id = event.import_id
            )
        ) AS matches_batch
    ) AS evidence
), proof_batches AS (
    SELECT transition_id, batch_id FROM observed
    UNION
    SELECT transition_id, batch_id FROM proof_events
), used_documents AS (
    SELECT proof.transition_id, batch.document_id
    FROM proof_batches AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    UNION
    SELECT observed.transition_id, linked.document_id
    FROM observed
    JOIN ingestion.observation_document AS linked ON linked.observation_id = observed.observation_id
), input_batches AS (
    SELECT transition_id, batch_id FROM proof_batches
    UNION
    SELECT used.transition_id, introduced.batch_id
    FROM used_documents AS used
    LEFT JOIN ingestion.document_batch_introduction AS introduced USING (document_id)
), manual_documents AS (
    SELECT DISTINCT used.transition_id
    FROM used_documents AS used
    JOIN targets AS target USING (transition_id)
    JOIN ingestion.document AS document ON document.id = used.document_id AND document.introduction_origin = 'manual_import'
        AND document.collected_at <= target.occurred_at
), provenance AS MATERIALIZED (
    SELECT batch.transition_id, batch.batch_id, input.event_id, input.execution_origin, input.accepted_at, input.received_at,
           knowledge.documentary_batch_operator_input(batch.batch_id,
               -- The delivery writes its receipt after its own decisions in the same transaction.
               CASE WHEN input.event_id = target.source_event_id AND target.occurred_at <= input.received_at
                    THEN input.received_at ELSE target.occurred_at END) AS operator_input
    FROM input_batches AS batch
    JOIN targets AS target USING (transition_id)
    LEFT JOIN LATERAL knowledge.documentary_projection_input(batch.batch_id) AS input USING (batch_id)
), inputs AS (
    SELECT transition_id, bool_or(operator_input IS TRUE) AS has_operator_input,
           bool_or(operator_input IS NULL) AS has_unknown_input_origin,
           bool_or((execution_origin = 'worker_enrichment' AND operator_input IS NULL) IS TRUE) AS has_untracked_admission
    FROM provenance
    GROUP BY transition_id
), triggers AS (
    SELECT proofs.transition_id,
           bool_or(((proofs.origin IN ('manual_proof_publication', 'batch_rebuild')
                     OR proofs.proof_collection_origin = 'manual_import')
                    AND (proofs.occurred_at <= target.occurred_at OR proofs.proof_transition_id = target.companion_transition_id)
                    OR input.operator_input IS TRUE) IS TRUE) AS operator_involved,
           bool_or(CASE
               WHEN proofs.origin IN ('manual_proof_publication', 'batch_rebuild')
                    OR proofs.proof_collection_origin = 'manual_import' THEN false
               WHEN proofs.origin = 'observation_batch' THEN
                   (proofs.source_event_id = input.event_id AND input.accepted_at <= proofs.occurred_at
                    AND (proofs.occurred_at <= target.occurred_at OR proofs.proof_transition_id = target.companion_transition_id)
                    AND proofs.evidence_trigger) IS NOT TRUE
                   OR input.operator_input IS NULL
               ELSE true
           END)
               FILTER (WHERE proofs.proof_transition_id <> proofs.transition_id) AS has_unknown_supporting_origin,
           bool_or(((proofs.origin, proofs.source_event_id) = ('observation_batch', input.event_id)
                    AND input.operator_input IS FALSE AND proofs.occurred_at BETWEEN input.accepted_at AND input.received_at
                    AND proofs.evidence_trigger
                    AND (target.method <> 'documented_lobbying_career' OR input.execution_origin = 'worker_enrichment')) IS TRUE)
               FILTER (WHERE proofs.proof_transition_id = proofs.transition_id) AS automatic_trigger
    FROM proof_events AS proofs
    JOIN archives AS target USING (transition_id)
    LEFT JOIN provenance AS input USING (transition_id, batch_id)
    GROUP BY proofs.transition_id
)
SELECT archive.transition_id, archive.verified_input_set,
       inputs.has_operator_input OR manual.transition_id IS NOT NULL AS has_operator_input,
       inputs.has_unknown_input_origin, triggers.automatic_trigger,
       inputs.has_untracked_admission OR archive.verified_admission IS FALSE AS has_untracked_enrichment_admission,
       triggers.operator_involved OR inputs.has_operator_input OR manual.transition_id IS NOT NULL AS operator_involved,
       coalesce(triggers.has_unknown_supporting_origin, false) AS has_unknown_supporting_origin,
       archive.verified_admission AS documentary_admission_verified
FROM archives AS archive
JOIN inputs USING (transition_id)
JOIN triggers USING (transition_id)
LEFT JOIN manual_documents AS manual USING (transition_id);

-- Keep the existing attribution rules for confirmations outside these two proof shapes.
DO $migration$
BEGIN
    EXECUTE 'CREATE VIEW knowledge.identity_first_confirmation_legacy_provenance AS ' ||
        pg_get_viewdef('knowledge.identity_first_confirmation_provenance'::regclass);
END
$migration$;

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_provenance AS
SELECT legacy.transition_id, legacy.method, legacy.origin, legacy.triggering_source, legacy.triggering_batch_origin,
       legacy.proof_collection_origin,
       coalesce(documentary.has_operator_input, legacy.has_operator_input) AS has_operator_input,
       coalesce(documentary.has_unknown_input_origin, legacy.has_unknown_input_origin) AS has_unknown_input_origin,
       coalesce(documentary.automatic_trigger, legacy.automatic_trigger) AS automatic_trigger,
       coalesce(documentary.has_untracked_enrichment_admission, legacy.has_untracked_enrichment_admission)
           AS has_untracked_enrichment_admission,
       coalesce(documentary.operator_involved, legacy.operator_involved) AS operator_involved,
       coalesce(documentary.verified_input_set, legacy.verified_input_set) AS verified_input_set,
       CASE
           WHEN documentary.transition_id IS NULL THEN legacy.discovery_origin
           WHEN documentary.operator_involved THEN 'operator_assisted'
           WHEN documentary.automatic_trigger AND documentary.verified_input_set
                AND NOT documentary.has_unknown_input_origin AND NOT documentary.has_unknown_supporting_origin
                AND NOT documentary.has_untracked_enrichment_admission THEN 'documented_automatic'
           ELSE 'undetermined'
       END AS discovery_origin,
       coalesce(documentary.has_unknown_supporting_origin, legacy.has_unknown_supporting_origin) AS has_unknown_supporting_origin,
       documentary.documentary_admission_verified
FROM knowledge.identity_first_confirmation_legacy_provenance AS legacy
LEFT JOIN knowledge.identity_first_confirmation_documentary_checks AS documentary USING (transition_id);
