-- The host selects candidates. The address itself never enters the database.
CREATE TABLE ingestion.organization_presence (
    observation_id bigint NOT NULL REFERENCES ingestion.organization_observation(observation_id) ON DELETE CASCADE,
    reference_id text NOT NULL,
    homepage text,
    address_fingerprint text,
    extent text NOT NULL,
    original_authority text NOT NULL,
    original_reference text NOT NULL,
    is_original boolean NOT NULL,
    PRIMARY KEY (observation_id, reference_id)
);
CREATE INDEX organization_presence_by_site ON ingestion.organization_presence (reference_id, observation_id);

-- Existing registration keys keep their own meaning. A site is an additional
-- lookup key for the same recheck, including the previous edition.
CREATE OR REPLACE VIEW knowledge.organization_registration_input AS
SELECT o.observation_id, o.batch_id, r.reference_id, r.is_primary
FROM ingestion.organization_registration r
JOIN ingestion.organization_observation o USING (observation_id)
UNION ALL
SELECT observation_id, batch_id, registry_identifiers[1], registry_authority
FROM ingestion.organization_observation
WHERE organization_kind = 'regional_council'
  AND cardinality(registry_identifiers) = 1 AND registry_identifiers[1] IS NOT NULL
UNION ALL
SELECT claim.observation_id, o.batch_id, claim.siren, claim.purpose IN ('register', 'candidate')
FROM ingestion.organization_siren_claim claim
JOIN ingestion.organization_observation o USING (observation_id)
UNION ALL
SELECT employer.observation_id, employer.batch_id, attestation.siren, false
FROM ingestion.biography_organization_attestation attestation
JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (p.batch_id, p.organization_key)
UNION ALL
SELECT site.observation_id, o.batch_id, site.reference_id, false
FROM ingestion.organization_presence site JOIN ingestion.organization_observation o USING (observation_id);

ALTER VIEW knowledge.registration_review_key RENAME TO registry_identifier_review_key;
CREATE VIEW knowledge.registration_review_key AS
SELECT reference_id FROM knowledge.registry_identifier_review_key
UNION
SELECT reference_id FROM ingestion.organization_presence GROUP BY reference_id HAVING count(*) > 1
UNION
SELECT reference_id FROM knowledge.identity_candidate
WHERE method = 'organization_presence' AND state <> 'superseded';

-- Use the document of the observation, including a per-record capture.
-- A newly accepted correction can remove the permission for a contact
-- before the next projection. Absence of the organization is not a correction.
CREATE VIEW read_model.current_organization_presence AS
SELECT p.*, i.entity_id, i.source, i.revision, o.normalized_name, o.registry_identifiers, o.invalid_siret,
       proof.external_id, doc.sha256, doc.url
FROM ingestion.organization_presence p
JOIN ingestion.organization_observation o USING (observation_id)
JOIN ingestion.batch b ON b.id = o.batch_id
CROSS JOIN LATERAL (
    SELECT entry.entity_id, entry.source, entry.revision
    FROM read_model.published_identity entry
    WHERE entry.observation_id = p.observation_id AND entry.kind = 'organization' LIMIT 1
) i
JOIN ingestion.observation proof ON proof.id = p.observation_id
LEFT JOIN ingestion.observation_document linked ON linked.observation_id = p.observation_id
JOIN ingestion.document doc ON doc.id = coalesce(linked.document_id, b.document_id)
WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = doc.id)
  AND NOT EXISTS (
      SELECT FROM ingestion.batch newer
      JOIN ingestion.organization_observation replacement ON replacement.batch_id = newer.id
      WHERE (newer.source, newer.publication_scope) = (b.source, b.publication_scope)
        AND newer.revision > b.revision AND replacement.source_entity_id = o.source_entity_id);

CREATE VIEW read_model.organization_presence_pair AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id,
       d.decision_observation_id, d.reference_id, d.rule_version, d.method,
       d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
       d.state, anchor.homepage
FROM knowledge.identity_candidate d
CROSS JOIN LATERAL (
    SELECT a.homepage FROM read_model.current_organization_presence a
    WHERE (a.observation_id, a.entity_id, a.reference_id) = (d.claim_observation_id, d.claimant_id, d.reference_id)
    LIMIT 1
) anchor
CROSS JOIN LATERAL (
    SELECT FROM read_model.current_organization_presence b
    WHERE (b.observation_id, b.entity_id, b.reference_id) = (d.decision_observation_id, d.subject_id, d.reference_id)
    LIMIT 1
) peer
WHERE (d.method, d.rule_version) = ('organization_presence', 1) AND d.state IN ('confirmed', 'ambiguous');

CREATE VIEW read_model.organization_presence_evidence AS
SELECT canonical_id, alias_id, claim_observation_id, decision_observation_id, reference_id,
       rule_version, method, canonical_observation_id, alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.organization_presence_pair WHERE state = 'confirmed';

ALTER VIEW read_model.organization_registration_links RENAME TO registered_organization_links;
CREATE VIEW read_model.organization_registration_links AS
SELECT * FROM read_model.registered_organization_links
UNION ALL
SELECT p.canonical_id, p.alias_id, p.method, p.rule_version, p.reference_id,
       p.canonical_observation_id, p.alias_observation_id, NULL::text AS authority, p.homepage AS identifier
FROM read_model.organization_presence_pair p
WHERE p.state = 'confirmed' AND read_model.equivalent_organization_anchor(p.alias_id) = p.canonical_id;
