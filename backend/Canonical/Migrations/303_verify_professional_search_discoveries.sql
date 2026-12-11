-- Validate the search group and the precise nomination that justified its admission.
CREATE FUNCTION knowledge.documentary_search_admission_matches(
    publisher_batch uuid, required_proofs bigint[], former bigint, appointment bigint,
    nominal_event uuid, legal bigint, publisher_event uuid DEFAULT NULL
) RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.batch_documentary_admission AS admission
        JOIN events.event_journal AS anchor ON anchor.event_id = admission.anchor_event_id
        CROSS JOIN LATERAL jsonb_array_elements(admission.proof_groups) AS proof(observations)
        WHERE admission.batch_id = $1 AND anchor.event_type = 'observation_batch_accepted'
          AND proof.observations = to_jsonb($2)
          AND ARRAY[$3, $4] <@ admission.context_observation_ids
          AND $5 = ANY(admission.context_event_ids || admission.anchor_event_id)
          AND (
              anchor.event_id = $7 OR EXISTS (
                  SELECT FROM unnest($2) AS witness(observation_id)
                  JOIN ingestion.observation AS observed ON observed.id = witness.observation_id
                  WHERE observed.batch_id = anchor.import_id
              ) OR EXISTS (
                  SELECT FROM ingestion.observation AS observed
                  WHERE observed.batch_id = anchor.import_id AND observed.id = ANY(ARRAY[$3, $4, $6])
                    AND observed.id = ANY(admission.context_observation_ids)
              )
          )
    );
$$;

CREATE VIEW knowledge.identity_confirmation_professional_search_archive AS
SELECT transition.id AS transition_id, transition.source_event_id, evidence.proof,
       registry_person.registry_person_observation_id, mobility.planned_position_observation_id,
       mobility.planned_organization_observation_id, mobility.legal_organization_observation_id,
       mobility.branch_relationship_observation_id, dependencies.supporting_transition_ids,
       publisher_binding.entity_id IS NULL AS requires_companion,
       trigger_event.import_id AS trigger_batch_id,
       coalesce(publisher_delivery.execution_origin = 'worker_enrichment'
           AND legal_delivery.execution_origin = 'worker_enrichment'
           AND knowledge.documentary_search_admission_matches(publisher_batch.id,
               CASE WHEN mobility.branch_relationship_observation_id IS NULL THEN
                   ARRAY[former.observation_id, planned.observation_id, (evidence.proof).registry_position_observation_id,
                         legal.observation_id]
               ELSE
                   ARRAY[canonical.observation_id, former.observation_id, (evidence.proof).cabinet_decision_observation_id,
                         planned.observation_id, planned_employer.observation_id, mobility.branch_relationship_observation_id,
                         branch.branch_observation_id, branch.parent_observation_id, registry_person.registry_person_observation_id,
                         registry.observation_id, (evidence.proof).registry_position_observation_id]
               END,
               former.observation_id, (evidence.proof).cabinet_decision_observation_id,
               dependencies.nominal_event_id, legal.observation_id)
           AND knowledge.documentary_search_admission_matches(legal_batch.id,
               array_remove(ARRAY[planned.observation_id, registry.observation_id,
                   (evidence.proof).registry_position_observation_id, mobility.branch_relationship_observation_id], NULL),
               former.observation_id, (evidence.proof).cabinet_decision_observation_id, dependencies.nominal_event_id,
               NULL, CASE WHEN mobility.branch_relationship_observation_id IS NOT NULL THEN publisher_delivery.event_id END),
           false) AS verified_admission
FROM knowledge.lobbying_documented_decision_evidence AS evidence
JOIN knowledge.identity_resolution_transition AS transition ON transition.id = evidence.transition_id
JOIN knowledge.lobbying_mobility_decision_evidence AS mobility USING (transition_id)
JOIN knowledge.lobbying_employer_registry_person_evidence AS registry_person
    ON registry_person.transition_id = evidence.transition_id
    AND registry_person.registry_person_observation_id = knowledge.lobbying_documentary_registry_person(evidence.proof)
JOIN knowledge.identity_evidence AS claimant ON (claimant.observation_id, claimant.entity_id) =
    (evidence.canonical_observation_id, (evidence.proof).canonical_id)
JOIN knowledge.identity_evidence AS alias ON (alias.observation_id, alias.entity_id) =
    (evidence.alias_observation_id, (evidence.proof).alias_id)
JOIN ingestion.person_observation AS canonical ON canonical.observation_id = evidence.canonical_observation_id
JOIN ingestion.position_observation AS former ON (former.observation_id, former.batch_id, former.person_key) =
    ((evidence.proof).former_position_observation_id, canonical.batch_id, canonical.source_entity_id)
JOIN ingestion.observation AS opinion ON (opinion.id, opinion.batch_id) = (canonical.observation_id, canonical.batch_id)
JOIN ingestion.position_observation AS planned ON (planned.observation_id, planned.batch_id, planned.person_key) =
    (mobility.planned_position_observation_id, canonical.batch_id, canonical.source_entity_id)
JOIN ingestion.organization_observation AS planned_employer
    ON (planned_employer.observation_id, planned_employer.batch_id, planned_employer.source_entity_id) =
       (mobility.planned_organization_observation_id, planned.batch_id, planned.organization_key)
JOIN ingestion.position_observation AS publisher_role
    ON publisher_role.observation_id = (evidence.proof).publisher_position_observation_id
JOIN ingestion.observation AS published ON (published.id, published.batch_id) =
    (publisher_role.observation_id, publisher_role.batch_id) AND published.visibility = 'public'
JOIN ingestion.batch AS publisher_batch ON publisher_batch.id = publisher_role.batch_id
JOIN ingestion.person_observation AS publisher_person
    ON (publisher_person.observation_id, publisher_person.batch_id, publisher_person.source_entity_id) =
       ((evidence.proof).publisher_person_observation_id, publisher_role.batch_id, publisher_role.person_key)
JOIN ingestion.organization_observation AS publisher_organization
    ON (publisher_organization.observation_id, publisher_organization.batch_id, publisher_organization.source_entity_id) =
       ((evidence.proof).publisher_organization_observation_id, publisher_role.batch_id, publisher_role.organization_key)
JOIN ingestion.observation AS named ON named.id = publisher_person.observation_id AND named.visibility = 'public'
    AND (named.source_record_id, named.observed_on, named.assertion_kind) =
        (published.source_record_id, published.observed_on, published.assertion_kind)
JOIN ingestion.observation AS stated_employer
    ON stated_employer.id = publisher_organization.observation_id AND stated_employer.visibility = 'public'
    AND (stated_employer.source_record_id, stated_employer.observed_on, stated_employer.assertion_kind) =
        (published.source_record_id, published.observed_on, published.assertion_kind)
LEFT JOIN knowledge.identity_evidence AS publisher_binding
    ON (publisher_binding.observation_id, publisher_binding.entity_id) =
       (publisher_person.observation_id, (evidence.proof).canonical_id)
JOIN ingestion.organization_observation AS registry ON registry.observation_id = (evidence.proof).registry_organization_observation_id
JOIN ingestion.batch AS registry_batch ON registry_batch.id = registry.batch_id
JOIN ingestion.batch AS opinion_batch ON opinion_batch.id = canonical.batch_id
LEFT JOIN ingestion.observation_document AS linked_publication ON linked_publication.observation_id = published.id
LEFT JOIN ingestion.observation_document AS linked_name ON linked_name.observation_id = named.id
LEFT JOIN ingestion.observation_document AS linked_employer ON linked_employer.observation_id = stated_employer.id
JOIN ingestion.document AS publication_document ON publication_document.source = publisher_batch.source
    AND publication_document.id = coalesce(linked_publication.document_id, publisher_batch.document_id)
    AND publication_document.id = coalesce(linked_name.document_id, publisher_batch.document_id)
    AND publication_document.id = coalesce(linked_employer.document_id, publisher_batch.document_id)
JOIN ingestion.document AS publisher_edition ON publisher_edition.id = publisher_batch.document_id
CROSS JOIN LATERAL (
    SELECT CASE
        WHEN published.assertion_kind = 'official_record' AND publisher_role.temporal_status = 'unknown'
             AND publication_document.external_id = publisher_batch.publication_scope THEN
            CASE WHEN publisher_role.affiliation_hearing_on <= published.observed_on
                 THEN publisher_role.affiliation_hearing_on
                 WHEN publisher_role.affiliation_hearing_on IS NULL
                      AND (publisher_role.source_published_on, published.observed_on) =
                          (publication_document.published_on, publication_document.published_on)
                 THEN publication_document.published_on END
        WHEN published.assertion_kind = 'declaration' AND publisher_role.affiliation_hearing_on IS NULL
             AND (publisher_role.source_published_on, published.observed_on) =
                 (publication_document.published_on, publication_document.published_on)
             AND named.locator = published.locator
             AND publisher_role.affiliation_organization_label = publisher_organization.display_name
             AND publisher_role.normalized_title <> '' AND publisher_person.family_name <> ''
             AND (
                 (publisher_role.temporal_status = 'observed_current' AND publisher_person.given_name <> ''
                  AND publication_document.url ~* '^https://[^/?#]+/[^?#]+\.pdf$')
                 OR (publisher_role.temporal_status IN ('unknown', 'observed_current')
                     AND publication_document.external_id = publisher_batch.publication_scope
                     AND publication_document.url ~ '^https://[^/?#[:space:]]+([/?#][^[:space:]]*)?$'
                     AND (publisher_edition.external_id, publisher_edition.source, publisher_edition.published_on,
                          publisher_edition.url, publisher_edition.sha256) =
                         (publication_document.external_id, publication_document.source, publication_document.published_on,
                          publication_document.url, publication_document.sha256))
             )
        THEN publication_document.published_on
    END AS attested_on
) AS date
LEFT JOIN ingestion.observation_document AS linked_opinion ON linked_opinion.observation_id = planned.observation_id
JOIN ingestion.document AS opinion_document ON opinion_document.id =
    coalesce(linked_opinion.document_id, opinion_batch.document_id)
JOIN ingestion.document AS registry_document ON registry_document.id = registry_batch.document_id
JOIN ingestion.organization_observation AS legal ON legal.observation_id = mobility.legal_organization_observation_id
JOIN ingestion.batch AS legal_batch ON (legal_batch.id, legal_batch.source, legal_batch.publication_scope) =
    (legal.batch_id, 'entreprises', (evidence.proof).siren)
JOIN ingestion.legal_unit_observation AS checked ON (checked.batch_id, checked.siren, checked.outcome) =
    (legal_batch.id, (evidence.proof).siren, 'checked')
JOIN events.event_journal AS trigger_event ON trigger_event.event_id = transition.source_event_id
    AND trigger_event.import_id IN (publisher_batch.id, legal_batch.id)
JOIN LATERAL knowledge.documentary_projection_input(publisher_batch.id) AS publisher_delivery
    ON publisher_delivery.received_at IS NOT NULL
JOIN LATERAL knowledge.documentary_projection_input(legal_batch.id) AS legal_delivery
    ON legal_delivery.received_at IS NOT NULL
LEFT JOIN LATERAL (
    SELECT branch_org.observation_id AS branch_observation_id, parent.observation_id AS parent_observation_id
    FROM ingestion.relationship_observation AS relation
    JOIN ingestion.organization_observation AS branch_org ON (branch_org.batch_id, branch_org.source_entity_id) =
        (relation.batch_id, relation.subject_key) AND branch_org.original_type = 'branche'
    JOIN ingestion.organization_observation AS parent ON (parent.batch_id, parent.source_entity_id) =
        (relation.batch_id, relation.object_key) AND parent.original_type = 'association'
    WHERE (relation.observation_id, relation.batch_id, relation.relationship_type) =
        (mobility.branch_relationship_observation_id, planned.batch_id, 'PART_OF')
      AND parent.normalized_name = planned_employer.normalized_name
      AND branch_org.normalized_name = publisher_organization.normalized_name
) AS branch ON true
CROSS JOIN LATERAL (
    SELECT array_agg(support.id ORDER BY support.id) AS supporting_transition_ids,
           (array_agg(support.source_event_id) FILTER (WHERE cabinet.transition_id IS NOT NULL))[1] AS nominal_event_id
    FROM knowledge.identity_resolution_dependency AS dependency
    JOIN knowledge.identity_resolution_transition AS support ON support.id = dependency.supporting_transition_id
    LEFT JOIN knowledge.identity_confirmation_nominal_cabinet_archive AS cabinet ON cabinet.transition_id = support.id
    WHERE dependency.transition_id = transition.id
    HAVING count(*) = 2 AND bool_and(support.current_state = 'confirmed')
       AND count(*) FILTER (WHERE
           (cabinet.claim_observation_id, cabinet.decision_observation_id, cabinet.hatvp_person_observation_id) =
           (former.observation_id, (evidence.proof).cabinet_decision_observation_id, canonical.observation_id)) = 1
       AND count(*) FILTER (WHERE (support.method, support.rule_version, support.claim_observation_id,
                                    support.decision_observation_id) =
           ('exact_legal_unit_siren', 1, legal.observation_id, registry.observation_id)) = 1
       AND NOT EXISTS (
           SELECT FROM knowledge.identity_resolution_dependency AS direct
           JOIN knowledge.identity_resolution_dependency AS indirect ON indirect.transition_id = direct.supporting_transition_id
           WHERE direct.transition_id = transition.id
       )
) AS dependencies
WHERE (transition.method, transition.rule_version, transition.current_state, transition.origin) =
    ('documented_lobbying_career', 1, 'confirmed', 'observation_batch')
  AND (transition.claim_observation_id, transition.decision_observation_id) =
      (evidence.canonical_observation_id, evidence.alias_observation_id)
  AND transition.proof_fingerprint = knowledge.lobbying_identity_proof_fingerprint(
      evidence.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
      mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id)
  AND publisher_role.affiliation_identity_role = 'mention'
  AND publisher_batch.publication_mode = 'snapshot' AND publisher_batch.publication_scope <> ''
  AND published.source_record_id = publisher_batch.publication_scope
  AND NOT publisher_role.temporal_conflict
  AND publisher_role.effective_from IS NULL AND publisher_role.effective_to IS NULL
  AND date.attested_on > greatest(opinion.observed_on, former.effective_to)
  AND planned.position_kind = 'professional_affiliation' AND planned.temporal_status = 'planned'
  AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended' AND NOT former.temporal_conflict
  AND former.effective_from < former.effective_to AND former.effective_to <= opinion.observed_on
  AND publisher_batch.source NOT IN (opinion_batch.source, registry_batch.source, 'employer-affiliation')
  AND publication_document.sha256 NOT IN (opinion_document.sha256, registry_document.sha256)
  AND legal.organization_kind = 'legal_unit' AND registry.organization_kind = 'registered_interest_organization'
  AND legal.invalid_siret IS NOT TRUE AND registry.invalid_siret IS NOT TRUE
  AND legal.registry_identifiers = ARRAY['siren:' || (evidence.proof).siren]
  AND registry.registry_identifiers = legal.registry_identifiers
  AND (evidence.proof).archived_mandate_observation_id IS NULL
  AND (publisher_binding.entity_id IS NULL OR evidence.alias_observation_id = registry_person.registry_person_observation_id)
  AND CASE WHEN mobility.branch_relationship_observation_id IS NULL THEN
      (evidence.proof).registry_role_kind = 'lobbying_representative'
      AND publisher_role.position_kind IN ('professional_affiliation', 'institutional_relations')
      ELSE (evidence.proof).registry_role_kind = 'registered_management'
      AND publisher_role.position_kind = 'professional_affiliation'
      AND branch.branch_observation_id IS NOT NULL AND publisher_role.affiliation_hearing_on = date.attested_on
      AND legal.normalized_name = registry.normalized_name
      END
  AND CASE WHEN trigger_event.import_id = publisher_batch.id THEN
      publisher_delivery.event_id = trigger_event.event_id AND transition.occurred_at <= publisher_delivery.received_at
      AND legal_delivery.received_at < transition.occurred_at
      ELSE legal_delivery.event_id = trigger_event.event_id AND transition.occurred_at <= legal_delivery.received_at
      AND publisher_delivery.received_at < transition.occurred_at
      END;

CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_documentary_checks AS
WITH targets AS MATERIALIZED (
    SELECT first.transition_id, first.method, first.source_event_id, first.occurred_at,
           publisher.batch_id AS publisher_batch_id
    FROM knowledge.identity_first_confirmation AS first
    LEFT JOIN knowledge.lobbying_documented_decision_evidence AS career USING (transition_id)
    LEFT JOIN ingestion.observation AS publisher ON publisher.id = (career.proof).publisher_position_observation_id
    LEFT JOIN ingestion.batch AS publication ON publication.id = publisher.batch_id
    LEFT JOIN ingestion.position_observation AS publication_role ON publication_role.observation_id = publisher.id
    WHERE first.origin = 'observation_batch'
      AND (((first.method, first.rule_version) = ('nominal_document', 2)
            AND EXISTS (
                SELECT FROM knowledge.nominal_cabinet_decision_evidence AS archive WHERE archive.transition_id = first.transition_id
            ))
           OR ((first.method, first.rule_version) = ('documented_lobbying_career', 1) AND (
               publication.source = 'employer-affiliation'
               OR (publication_role.affiliation_identity_role = 'mention'
                   AND (career.proof).cabinet_decision_observation_id IS NOT NULL
                   AND (career.proof).registry_role_kind IN ('lobbying_representative', 'registered_management'))
           )))
), career_archives AS MATERIALIZED (
    SELECT archive.transition_id, archive.source_event_id, archive.proof, archive.registry_person_observation_id,
           archive.planned_position_observation_id, archive.planned_organization_observation_id,
           archive.legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id,
           archive.supporting_transition_ids, true AS requires_companion, archive.publisher_batch_id AS trigger_batch_id,
           coalesce(legal_input.execution_origin = 'worker_enrichment'
               AND knowledge.documentary_admission_includes(archive.publisher_batch_id,
                   ARRAY[archive.planned_position_observation_id, (archive.proof).registry_organization_observation_id,
                         (archive.proof).registry_position_observation_id, archive.legal_organization_observation_id])
               AND knowledge.documentary_admission_includes(archive.legal_batch_id,
                   ARRAY[archive.planned_position_observation_id, (archive.proof).registry_organization_observation_id,
                         (archive.proof).registry_position_observation_id]), false) AS verified_admission
    FROM knowledge.identity_confirmation_employer_archive AS archive
    LEFT JOIN LATERAL knowledge.documentary_projection_input(archive.legal_batch_id) AS legal_input ON true
    UNION ALL
    SELECT transition_id, source_event_id, proof, registry_person_observation_id,
           planned_position_observation_id, planned_organization_observation_id, legal_organization_observation_id,
           branch_relationship_observation_id, supporting_transition_ids, requires_companion, trigger_batch_id,
           verified_admission
    FROM knowledge.identity_confirmation_professional_search_archive
), archives AS MATERIALIZED (
    SELECT target.*, companion.transition_id AS companion_transition_id, career.trigger_batch_id,
           CASE WHEN target.method = 'nominal_document' THEN cabinet.transition_id IS NOT NULL AND NOT EXISTS (
               SELECT FROM knowledge.identity_resolution_dependency AS dependency WHERE dependency.transition_id = target.transition_id
           ) ELSE career.transition_id IS NOT NULL AND
                (NOT career.requires_companion OR companion.transition_id IS NOT NULL) END AS verified_input_set,
           CASE WHEN target.method = 'documented_lobbying_career'
                THEN coalesce(career.verified_admission, false) END AS verified_admission
    FROM targets AS target
    LEFT JOIN knowledge.identity_confirmation_nominal_cabinet_archive AS cabinet USING (transition_id)
    LEFT JOIN knowledge.identity_confirmation_matching_archive AS matching ON matching.transition_id = target.transition_id
        AND target.method = 'documented_lobbying_career'
    LEFT JOIN career_archives AS career ON career.transition_id = matching.transition_id
    LEFT JOIN LATERAL (
        SELECT min(other.transition_id) AS transition_id
        FROM career_archives AS other
        WHERE career.requires_companion AND other.requires_companion
          AND other.source_event_id = career.source_event_id AND other.transition_id <> career.transition_id
          AND other.supporting_transition_ids = career.supporting_transition_ids
          AND other.branch_relationship_observation_id IS NOT DISTINCT FROM career.branch_relationship_observation_id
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
                THEN event.import_id = coalesce(target.trigger_batch_id, target.publisher_batch_id)
                ELSE evidence.matches_batch END AS evidence_trigger
    FROM proof_path AS path
    JOIN archives AS target ON target.transition_id = path.root_transition_id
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
