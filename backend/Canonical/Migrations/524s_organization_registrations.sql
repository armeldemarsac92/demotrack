-- Keys partition the audit by canonical type and issuer. An authority may
-- include punctuation. The length prefix keeps its boundary unambiguous.
ALTER TABLE ingestion.organization_registration
    ADD COLUMN reference_id text GENERATED ALWAYS AS
        ('organization:' || length(authority)::text || ':' || authority || ':' || identifier) STORED;
CREATE INDEX organization_registration_key ON ingestion.organization_registration (reference_id, is_primary);

-- Re-examining a council also covers any other registration attached
-- to the same entity, including a representative promoted after withdrawal.
CREATE VIEW knowledge.organization_registration_input AS
SELECT o.observation_id, o.batch_id, r.reference_id, r.is_primary
FROM ingestion.organization_registration r JOIN ingestion.organization_observation o USING (observation_id)
UNION ALL
SELECT observation_id, batch_id, registry_identifiers[1], registry_authority
FROM ingestion.organization_observation
WHERE organization_kind = 'regional_council'
  AND cardinality(registry_identifiers) = 1 AND registry_identifiers[1] IS NOT NULL;

CREATE VIEW knowledge.registration_input AS
SELECT p.observation_id, p.batch_id, r.reference_id
FROM ingestion.person_registration r JOIN ingestion.person_observation p USING (observation_id)
UNION ALL
SELECT observation_id, batch_id, reference_id FROM knowledge.organization_registration_input;

-- Enumerate both current pairs and old decisions that have lost a witness.
CREATE VIEW knowledge.registration_review_key AS
SELECT reference_id FROM knowledge.person_registration_review_key
UNION
SELECT r.reference_id FROM knowledge.organization_registration_input r
JOIN knowledge.maintained_batch b ON b.id = r.batch_id
GROUP BY r.reference_id HAVING bool_or(r.is_primary) AND bool_or(NOT r.is_primary)
UNION
SELECT reference_id FROM knowledge.identity_candidate
WHERE method IN ('official_organization_registration', 'exact_regional_council') AND rule_version = 1 AND state <> 'superseded';

CREATE OR REPLACE VIEW read_model.registered_organization_entry AS
SELECT actor.entity_id, credential.authority, credential.identifier, credential.is_primary,
       document.sha256 AS document_sha256, detail.organization_kind,
       credential.observation_id, credential.reference_id
FROM ingestion.organization_registration credential
JOIN ingestion.organization_observation detail USING (observation_id)
JOIN ingestion.batch batch ON batch.id = detail.batch_id AND batch.publication_scope = ''
JOIN knowledge.source_projection current USING (source, revision)
CROSS JOIN LATERAL (
    SELECT * FROM read_model.projected_identity p
    WHERE (p.observation_id, p.kind, p.source_entity_id) =
          (credential.observation_id, 'organization', detail.source_entity_id)
      AND (p.source, p.revision, p.document_id) = (batch.source, batch.revision, batch.document_id)
    LIMIT 1
) actor
JOIN knowledge.identity registered ON registered.id = actor.entity_id
    AND (registered.source, registered.kind, registered.source_entity_id) =
        (actor.source, actor.kind, actor.source_entity_id)
LEFT JOIN ingestion.observation_document original ON original.observation_id = credential.observation_id
JOIN ingestion.document document ON (document.source, document.id) =
    (batch.source, coalesce(original.document_id, batch.document_id))
CROSS JOIN LATERAL (
    SELECT FROM read_model.published_identity p WHERE p.entity_id = actor.entity_id
        AND p.observation_id = credential.observation_id LIMIT 1
) visible
WHERE EXISTS (
    SELECT FROM ingestion.public_observation proof
    WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id) =
          (credential.observation_id, batch.id, actor.kind, actor.external_id)
      AND proof.assertion_kind = 'official_record' OFFSET 0
)
AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
AND NOT EXISTS (
    SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
      AND newer.publication_scope = '' AND newer.revision > batch.revision
);

-- A published pair must have two addressable public observation proofs.
-- The pg1 payload has a 2,048-character base64url limit (1,536 UTF-8 bytes).
CREATE FUNCTION read_model.organization_proof_is_addressable(observation bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
        WHERE o.id = observation AND b.source COLLATE "C" ~ '^[A-Za-z0-9_-]{1,64}$'
          AND b.revision > 0 AND octet_length(o.external_id) BETWEEN 1 AND 1536
    )
$$;

-- This is the evidence behind an existing decision. A technical profile
-- key does not participate in the lookup and cannot establish a link.
CREATE VIEW read_model.organization_registration_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id,
       d.decision_observation_id, d.reference_id, d.rule_version, d.method,
       anchor.observation_id AS canonical_observation_id, peer.observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
JOIN read_model.registered_organization_entry anchor ON (anchor.entity_id, anchor.observation_id, anchor.reference_id) =
    (d.claimant_id, d.claim_observation_id, d.reference_id)
JOIN read_model.registered_organization_entry peer ON (peer.entity_id, peer.observation_id, peer.reference_id) =
    (d.subject_id, d.decision_observation_id, d.reference_id)
WHERE (d.method, d.rule_version, d.state) = ('official_organization_registration', 1, 'confirmed')
  AND read_model.organization_proof_is_addressable(d.claim_observation_id)
  AND read_model.organization_proof_is_addressable(d.decision_observation_id)
  AND anchor.is_primary AND NOT peer.is_primary AND anchor.document_sha256 <> peer.document_sha256
  AND (anchor.authority, anchor.identifier, anchor.organization_kind) =
      (peer.authority, peer.identifier, peer.organization_kind);

CREATE OR REPLACE VIEW read_model.regional_council_identity_link_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.claim_observation_id, decision.decision_observation_id, decision.reference_id,
       decision.rule_version, decision.method, anchor.observation_id AS canonical_observation_id,
       peer.observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate decision
JOIN ingestion.organization_observation anchor ON anchor.observation_id = decision.claim_observation_id
JOIN ingestion.organization_observation peer ON peer.observation_id = decision.decision_observation_id
WHERE (decision.method, decision.rule_version, decision.state) = ('exact_regional_council', 1, 'confirmed')
  AND anchor.registry_authority AND NOT peer.registry_authority
  AND EXISTS (
      SELECT FROM knowledge.regional_council_identifier_proof
      WHERE (entity_id, observation_id, reference_id) =
          (decision.claimant_id, decision.claim_observation_id, decision.reference_id) OFFSET 0
  )
  AND EXISTS (
      SELECT FROM knowledge.regional_council_identifier_proof
      WHERE (entity_id, observation_id, reference_id) =
          (decision.subject_id, decision.decision_observation_id, decision.reference_id) OFFSET 0
  )
  AND read_model.organization_proof_is_addressable(decision.claim_observation_id)
  AND read_model.organization_proof_is_addressable(decision.decision_observation_id);
