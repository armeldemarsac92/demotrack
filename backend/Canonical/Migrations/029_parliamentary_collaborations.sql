ALTER TABLE ingestion.position_observation
    ADD COLUMN employer_person_key text,
    ADD COLUMN employer_position_key text,
    ADD FOREIGN KEY (batch_id, employer_person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id),
    ADD FOREIGN KEY (batch_id, employer_position_key) REFERENCES ingestion.observation (batch_id, external_id),
    ADD CHECK (employer_position_key IS NULL OR employer_person_key IS NOT NULL);

ALTER TABLE knowledge.position
    ADD COLUMN employer_person_id uuid REFERENCES knowledge.identity (id),
    ADD COLUMN employer_position_observation_id bigint REFERENCES ingestion.position_observation (observation_id);

ALTER TABLE read_model.projected_position
    ADD COLUMN employer_person_id uuid REFERENCES knowledge.identity (id),
    ADD COLUMN employer_position_observation_id bigint REFERENCES ingestion.position_observation (observation_id);

CREATE INDEX projected_position_employer_idx ON read_model.projected_position (employer_person_id, observation_id)
    WHERE employer_person_id IS NOT NULL;

CREATE INDEX parliamentary_collaboration_withdrawal_alias_idx
    ON ingestion.observation_withdrawal_key (external_id, observation_id)
    WHERE scope = 'observation' AND starts_with(external_id, 'assemblee:collaboration');

CREATE VIEW ingestion.public_parliamentary_collaboration AS
SELECT role.observation_id, role.person_id, role.employer_person_id, role.employer_position_observation_id,
       role.source, role.revision, role.document_id
FROM read_model.projected_position AS role
JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
JOIN ingestion.source AS active ON (active.key, active.revision) = (role.source, role.revision)
JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (role.source, role.revision)
JOIN read_model.projected_position AS mandate ON mandate.observation_id = role.employer_position_observation_id
    AND mandate.person_id = role.employer_person_id AND mandate.organization_id = role.organization_id
    AND (mandate.source, mandate.revision, mandate.document_id) = (role.source, role.revision, role.document_id)
JOIN ingestion.position_observation AS mandate_detail ON mandate_detail.observation_id = mandate.observation_id
    AND mandate_detail.position_kind = 'parliamentary_mandate'
JOIN read_model.projected_identity AS collaborator ON collaborator.entity_id = role.person_id AND collaborator.kind = 'person'
    AND (collaborator.source, collaborator.revision, collaborator.document_id) = (role.source, role.revision, role.document_id)
JOIN read_model.projected_identity AS employer ON employer.entity_id = role.employer_person_id AND employer.kind = 'person'
    AND (employer.source, employer.revision, employer.document_id) = (role.source, role.revision, role.document_id)
JOIN read_model.projected_identity AS chamber ON chamber.entity_id = mandate.organization_id AND chamber.kind = 'organization'
    AND (chamber.source, chamber.revision, chamber.document_id) = (role.source, role.revision, role.document_id)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
) AS role_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = mandate.observation_id LIMIT 1
) AS mandate_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = collaborator.observation_id LIMIT 1
) AS collaborator_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = employer.observation_id LIMIT 1
) AS employer_proof
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = chamber.observation_id LIMIT 1
) AS chamber_proof
WHERE role.source = 'assemblee' AND detail.position_kind = 'parliamentary_collaboration';

CREATE OR REPLACE VIEW read_model.identity AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
) AND (
    projected.source <> 'hatvp' OR projected.kind <> 'organization' OR EXISTS (
        SELECT FROM read_model.projected_position AS role
        JOIN ingestion.public_observation AS evidence ON evidence.id = role.observation_id
        WHERE role.organization_id = projected.entity_id AND role.source = projected.source
          AND role.document_id = projected.document_id AND role.source_record_id = projected.source_record_id
    )
) AND (
    projected.source <> 'entreprises' OR EXISTS (
        SELECT FROM read_model.legal_unit AS legal
        WHERE legal.observation_id = projected.observation_id AND legal.entity_id = projected.entity_id
    )
) AND (
    projected.source <> 'assemblee' OR NOT starts_with(projected.source_entity_id, 'assemblee:collaboration-person:')
    OR EXISTS (
        SELECT FROM ingestion.public_parliamentary_collaboration AS role
        WHERE role.person_id = projected.entity_id AND role.document_id = projected.document_id
    )
);

CREATE OR REPLACE VIEW read_model.position AS
SELECT projected.observation_id, projected.person_id, projected.organization_id,
       detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
       observation.observed_on, detail.effective_from, detail.effective_to,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references,
       coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       detail.temporal_conflict, detail.declared_retained,
       projected.employer_person_id, projected.employer_position_observation_id
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS person ON person.entity_id = projected.person_id
LEFT JOIN read_model.identity AS organization ON organization.entity_id = projected.organization_id
WHERE (projected.organization_id IS NULL OR organization.entity_id IS NOT NULL)
  AND (projected.employer_person_id IS NULL OR EXISTS (
      SELECT FROM read_model.identity AS employer WHERE employer.entity_id = projected.employer_person_id
  ))
  AND (projected.employer_position_observation_id IS NULL OR EXISTS (
      SELECT FROM ingestion.public_observation AS mandate WHERE mandate.id = projected.employer_position_observation_id
  ))
  AND (detail.position_kind <> 'parliamentary_collaboration' OR EXISTS (
      SELECT FROM ingestion.public_parliamentary_collaboration AS role WHERE role.observation_id = projected.observation_id
  ));
