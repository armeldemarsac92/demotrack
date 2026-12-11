CREATE OR REPLACE VIEW read_model.shared_employment_candidate AS
SELECT declared.observation_id, declared.person_id, declared.employer_person_id AS employer_id,
       declared.employer_person_id, declared.employer_position_observation_id,
       NULL::text AS siren, NULL::text AS employer_source_name,
       'declared-parliamentary-employment'::text AS relation_type,
       declared.started_on, declared.started_precision, declared.ended_on, declared.ended_precision,
       ARRAY[declared.employer_observation_id, declared.employer_position_observation_id] AS corroboration_ids
FROM read_model.declared_parliamentary_employment AS declared
UNION ALL
SELECT collaboration.observation_id, collaboration.person_id, collaboration.employer_person_id,
       collaboration.employer_person_id, collaboration.employer_position_observation_id,
       NULL, NULL, 'official-parliamentary-employment',
       detail.effective_from, coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END),
       detail.effective_to, coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END),
       ARRAY[employer.observation_id, collaboration.employer_position_observation_id]
FROM ingestion.public_parliamentary_collaboration AS collaboration
JOIN ingestion.position_observation AS detail ON detail.observation_id = collaboration.observation_id
JOIN ingestion.observation AS proof ON proof.id = collaboration.observation_id AND proof.assertion_kind = 'official_record'
JOIN read_model.projected_identity AS employer ON employer.entity_id = collaboration.employer_person_id
WHERE NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
UNION ALL
SELECT position.observation_id, position.person_id, legal.entity_id,
       NULL, NULL, legal.siren, organization.normalized_name, 'documented-professional-employment',
       detail.effective_from, coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END),
       detail.effective_to, coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END),
       ARRAY[identifier.id, legal.observation_id]
FROM ingestion.position_observation AS detail
JOIN read_model.projected_position AS position ON position.observation_id = detail.observation_id
JOIN ingestion.batch AS edition ON edition.id = detail.batch_id
    AND (edition.source, edition.revision, edition.document_id) = (position.source, position.revision, position.document_id)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id)
    = (detail.batch_id, detail.organization_key)
LEFT JOIN ingestion.observation_document AS employment_document ON employment_document.observation_id = detail.observation_id
LEFT JOIN ingestion.observation_document AS identifier_document ON identifier_document.observation_id = organization.observation_id
CROSS JOIN LATERAL (
    SELECT id, locator, assertion_kind, source_record_id
    FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
) AS employment
CROSS JOIN LATERAL (
    SELECT id FROM ingestion.public_observation
    WHERE id = organization.observation_id AND source_record_id = employment.source_record_id
      AND assertion_kind = employment.assertion_kind
      AND (locator = employment.locator OR starts_with(locator, employment.locator || '/'))
    LIMIT 1
) AS identifier
CROSS JOIN LATERAL (
    SELECT legal.entity_id, legal.siren, legal.observation_id
    FROM read_model.legal_unit AS legal
    JOIN read_model.legal_unit_status AS status ON status.siren = legal.siren AND status.outcome = 'checked'
    WHERE legal.siren = substr(organization.registry_identifiers[1], 7)
    LIMIT 1
) AS legal
-- The ingestion type must explicitly certify employment. A generic professional
-- activity, a company office or a registry match does not establish that fact.
WHERE detail.position_kind = 'employment' AND NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
  AND CASE WHEN edition.publication_scope <> '' THEN
      read_model.graph_scope_is_current(edition.source, edition.publication_scope, edition.revision)
      AND EXISTS (
          SELECT FROM knowledge.identity_evidence AS employer
          WHERE (employer.observation_id, employer.entity_id) = (organization.observation_id, position.organization_id)
      )
      AND EXISTS (
          SELECT FROM ingestion.person_observation AS person
          JOIN knowledge.identity_evidence AS worker ON (worker.observation_id, worker.entity_id) =
              (person.observation_id, position.person_id)
          JOIN ingestion.public_observation AS proof ON proof.id = person.observation_id
          WHERE (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
      )
  ELSE EXISTS (
      SELECT FROM ingestion.source AS active
      JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (active.key, active.revision)
      JOIN read_model.projected_identity AS visible ON visible.entity_id = position.organization_id
          AND (visible.source, visible.revision, visible.document_id) = (edition.source, edition.revision, edition.document_id)
      WHERE (active.key, active.revision) = (edition.source, edition.revision)
        AND visible.observation_id = organization.observation_id
  ) END
  AND employment.assertion_kind IN ('official_record', 'declaration')
  AND cardinality(organization.registry_identifiers) = 1 AND organization.invalid_siret IS NOT TRUE
  AND organization.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
  AND coalesce(employment_document.document_id, edition.document_id) =
      coalesce(identifier_document.document_id, edition.document_id)
  AND coalesce(employment_document.document_id, edition.document_id) <> (
      SELECT coalesce(linked.document_id, batch.document_id)
      FROM ingestion.observation AS proof
      JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
      LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
      WHERE proof.id = legal.observation_id
  );

CREATE OR REPLACE FUNCTION read_model.shared_employer_worker_proof(worker_id uuid) RETURNS bigint
LANGUAGE sql STABLE STRICT AS $$
    SELECT fact.observation_id
    FROM read_model.graph_members(worker_id) AS member(entity_id)
    JOIN read_model.career_fact AS fact ON fact.person_id = member.entity_id AND fact.institutional
    WHERE read_model.search_identity_is_current(member.entity_id)
      AND read_model.career_edition_is_current(fact.source, fact.revision)
      AND read_model.career_position_is_public(fact.observation_id)
    ORDER BY fact.observation_id
    LIMIT 1;
$$;
