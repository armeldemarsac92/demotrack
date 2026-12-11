ALTER TABLE ingestion.bodacc_mandate_check
    ADD COLUMN request_hash text CHECK (request_hash ~ '^[0-9a-f]{64}$');

-- Keep the serialized facts used to calculate the document hash.
ALTER TABLE ingestion.bodacc_mandate_notice
    ADD COLUMN verified_facts text CHECK (jsonb_typeof(verified_facts::jsonb) = 'object');

CREATE INDEX projected_hatvp_position_external_idx ON read_model.projected_position (external_id)
    WHERE source = 'hatvp';

-- Use immutable typed inputs so a completed check can survive replacement of the HATVP export.
CREATE VIEW ingestion.hatvp_bodacc_request AS
SELECT detail.observation_id AS position_observation_id, position.external_id AS position_key,
       detail.batch_id, batch.revision, batch.document_id, position.source_record_id,
       person.observation_id AS person_observation_id,
       organization.observation_id AS organization_observation_id,
       declaration.observation_id AS declaration_observation_id,
       position.locator AS position_locator, filing.locator AS declaration_locator,
       encode(sha256(convert_to(jsonb_build_array(
           person.given_name, person.family_name, organization.display_name, detail.title,
           detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision,
           position.source_record_id, declaration.provider_id, declaration.provider_version,
           declaration.declaration_kind, declaration.filed_value, declaration.filed_precision
       )::text, 'UTF8')), 'hex') AS request_hash
FROM ingestion.position_observation AS detail
JOIN ingestion.observation AS position ON position.id = detail.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id AND batch.source = 'hatvp'
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id)
    = (detail.batch_id, detail.organization_key)
JOIN ingestion.observation AS filing ON (filing.batch_id, filing.external_id) = (detail.batch_id, position.source_record_id)
    AND filing.source_record_id = position.source_record_id
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
    AND (declaration.batch_id, declaration.person_key) = (detail.batch_id, detail.person_key)
WHERE detail.position_kind = 'management'
  AND position.assertion_kind = 'declaration' AND position.visibility = 'public'
  AND filing.assertion_kind = 'declaration' AND filing.visibility = 'public'
  AND position.locator LIKE '%/participationDirigeantDto/items[%'
  AND organization.organization_kind = 'declared_organization' AND organization.sector = 'unknown'
  AND cardinality(organization.registry_identifiers) = 0
  AND NOT detail.temporal_conflict AND detail.declared_retained IS DISTINCT FROM false
  AND detail.effective_from IS NOT NULL AND detail.effective_from_precision IS NOT NULL
  AND detail.effective_to IS NOT NULL AND detail.effective_to_precision IS NOT NULL
  AND declaration.filed_value IS NOT NULL AND declaration.filed_precision IS NOT NULL;

UPDATE ingestion.bodacc_mandate_check AS check_row
SET request_hash = request.request_hash
FROM ingestion.hatvp_bodacc_request AS request, ingestion.batch AS batch
WHERE request.position_observation_id = check_row.position_observation_id
  AND batch.id = check_row.batch_id AND batch.source = 'bodacc' AND batch.publication_scope = request.position_key;

CREATE OR REPLACE VIEW ingestion.current_hatvp_bodacc_position AS
SELECT role.observation_id AS position_observation_id, role.external_id AS position_key,
       role.person_id, role.organization_id, request.batch_id,
       request.person_observation_id, request.organization_observation_id, request.declaration_observation_id,
       request.position_locator, request.declaration_locator, request.request_hash
FROM read_model.projected_position AS role
JOIN ingestion.source AS active ON active.key = role.source AND active.revision = role.revision
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (role.source, role.revision)
JOIN ingestion.hatvp_bodacc_request AS request ON request.position_observation_id = role.observation_id
    AND request.position_key = role.external_id
    AND (request.revision, request.document_id) = (role.revision, role.document_id)
JOIN read_model.projected_identity AS person_identity ON person_identity.entity_id = role.person_id
    AND (person_identity.observation_id, person_identity.source, person_identity.revision) =
        (request.person_observation_id, role.source, role.revision)
JOIN read_model.projected_identity AS organization_identity ON organization_identity.entity_id = role.organization_id
    AND (organization_identity.observation_id, organization_identity.source, organization_identity.revision) =
        (request.organization_observation_id, role.source, role.revision)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
) AS position_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.declaration_observation_id LIMIT 1
) AS declaration_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.person_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS person_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.organization_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS organization_evidence
WHERE role.source = 'hatvp';

CREATE OR REPLACE VIEW ingestion.verified_bodacc_mandate AS
SELECT mandate.batch_id, position.position_observation_id, position.position_key,
       position.person_id, position.organization_id, position.declaration_observation_id,
       position.position_locator, position.declaration_locator, mandate.siren, mandate.collected_at,
       batch.revision, batch.document_id, mandate.position_observation_id AS checked_position_observation_id,
       mandate.request_hash
FROM ingestion.bodacc_mandate_check AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id AND batch.source = 'bodacc'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.current_hatvp_bodacc_position AS position ON position.position_key = batch.publication_scope
    AND position.request_hash = mandate.request_hash
WHERE mandate.outcome = 'confirmed'
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
      AND ((withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id)
        OR (withdrawal.scope = 'observation' AND withdrawal.external_id = position.position_key))
  )
  AND 2 = (
    SELECT count(DISTINCT notice.external_id)
    FROM ingestion.bodacc_mandate_notice AS proof
    JOIN ingestion.document AS notice ON notice.id = proof.document_id
    WHERE proof.batch_id = mandate.batch_id AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
          AND ((withdrawal.scope = 'document' AND withdrawal.external_id = notice.external_id)
            OR (withdrawal.scope = 'observation' AND withdrawal.external_id = notice.version))
    )
  );
