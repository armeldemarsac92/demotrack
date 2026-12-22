-- Admission is keyed by the publisher's record. A receipt can contain
-- several records in databases imported before per-record publication.
CREATE TABLE ingestion.filing_edition (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source text NOT NULL REFERENCES ingestion.source (key),
    record_key text NOT NULL CHECK (record_key <> ''),
    native_revision bigint NOT NULL CHECK (native_revision >= 0),
    document_id bigint,
    batch_id uuid REFERENCES ingestion.batch ON DELETE CASCADE,
    active boolean NOT NULL,
    revoked boolean NOT NULL,
    confirmed_at timestamptz NOT NULL,
    -- A correction withheld on arrival advances the native revision without
    -- storing the withdrawn content or creating a public document or event.
    CHECK ((batch_id IS NULL) = (document_id IS NULL)),
    UNIQUE (batch_id, document_id),
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
);
CREATE UNIQUE INDEX filing_current_record ON ingestion.filing_edition (source, record_key) WHERE active;

-- One entity has one displayed name and may cite many independent filings.
-- A pending replacement cannot publish either the old or the new version.
CREATE VIEW knowledge.current_filing AS
SELECT owner.entity_id, b.source, org.source_entity_id, b.revision, org.observation_id,
       f.document_id, b.id AS batch_id, f.record_key, doc.published_on
FROM ingestion.filing_edition f
JOIN ingestion.batch b ON (b.id, b.source) = (f.batch_id, f.source)
JOIN ingestion.source_scope accepted ON (accepted.source, accepted.scope, accepted.revision) =
    (b.source, b.publication_scope, b.revision)
JOIN knowledge.scope_projection projected ON (projected.source, projected.scope, projected.revision) =
    (b.source, b.publication_scope, b.revision)
JOIN ingestion.document doc ON (doc.id, doc.external_id) = (f.document_id, f.record_key)
JOIN ingestion.organization_observation org ON org.batch_id = b.id
LEFT JOIN ingestion.observation_document linked ON linked.observation_id = org.observation_id
JOIN knowledge.identity_evidence owner ON owner.observation_id = org.observation_id
JOIN knowledge.identity entity ON (entity.id, entity.source, entity.kind, entity.source_entity_id) =
    (owner.entity_id, b.source, 'organization', org.source_entity_id)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation WHERE id = org.observation_id AND batch_id = b.id LIMIT 1
) proof
WHERE f.active AND NOT f.revoked AND coalesce(linked.document_id, b.document_id) = f.document_id;

CREATE OR REPLACE VIEW knowledge.direct_organization_siren AS
SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
       coalesce(linked.document_id, b.document_id) AS document_id, b.id AS batch_id,
       claim.siren, o.registry_identifiers, claim.purpose
FROM ingestion.organization_siren_claim claim
JOIN ingestion.organization_observation o USING (observation_id)
JOIN read_model.projected_identity entry USING (observation_id)
JOIN knowledge.identity recorded ON (recorded.id, recorded.source, recorded.kind, recorded.source_entity_id) =
    (entry.entity_id, entry.source, entry.kind, entry.source_entity_id)
JOIN ingestion.batch b ON (b.id, b.source, b.revision, b.document_id) =
    (o.batch_id, entry.source, entry.revision, entry.document_id)
LEFT JOIN ingestion.observation_document linked USING (observation_id)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation WHERE id = o.observation_id AND batch_id = b.id LIMIT 1
) proof
WHERE entry.kind = 'organization' AND entry.source_entity_id = o.source_entity_id
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = linked.document_id)
  AND NOT EXISTS (
      SELECT FROM read_model.legal_unit_status blocked
      WHERE claim.purpose = 'register' AND blocked.siren = claim.siren
        AND blocked.outcome IN ('restricted', 'outside-scope'))
  AND ((claim.purpose = 'register' AND EXISTS (
          SELECT FROM ingestion.source_scope accepted JOIN knowledge.scope_projection projected USING (source, scope, revision)
          WHERE (accepted.source, accepted.scope, accepted.revision) = (b.source, b.publication_scope, b.revision)))
       OR (b.publication_scope = '' AND b.publication_mode = 'snapshot' AND EXISTS (
           SELECT FROM knowledge.source_projection current
           WHERE current.source = b.source AND current.revision = b.revision
             AND NOT EXISTS (SELECT FROM ingestion.batch newer
                             WHERE newer.source = b.source AND newer.publication_scope = '' AND newer.revision > b.revision)
       )))
UNION ALL
SELECT f.entity_id, f.source, f.source_entity_id, f.revision, f.observation_id,
       f.document_id, f.batch_id, claim.siren, org.registry_identifiers, claim.purpose
FROM knowledge.current_filing f
JOIN ingestion.organization_siren_claim claim USING (observation_id)
JOIN ingestion.organization_observation org USING (observation_id)
WHERE claim.purpose = 'identity';

CREATE OR REPLACE VIEW read_model.legal_unit_directory AS
SELECT proof.observation_id, proof.entity_id
FROM knowledge.direct_organization_siren proof
JOIN ingestion.organization_observation org USING (observation_id)
WHERE org.organization_kind = 'legal_unit' AND (proof.purpose = 'identity' OR
    (proof.purpose = 'register' AND EXISTS (
        SELECT FROM knowledge.legal_unit_selection selected
        JOIN knowledge.legal_unit_support support USING (siren)
        JOIN ingestion.batch b ON b.id = support.batch_id
        WHERE (selected.siren, selected.observation_id) = (proof.siren, proof.observation_id)
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = support.document_id)
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = support.observation_id OFFSET 0)
          AND NOT EXISTS (SELECT FROM knowledge.superseded_edition old WHERE (old.source, old.revision) = (b.source, b.revision))
          AND NOT EXISTS (SELECT FROM ingestion.filing_edition f
                          WHERE (f.batch_id, f.document_id) = (support.batch_id, support.document_id)
                            AND (NOT f.active OR f.revoked))
          AND ((b.publication_scope = '' AND EXISTS (
                  SELECT FROM knowledge.source_projection current
                  WHERE (current.source, current.revision) = (b.source, b.revision)))
              OR (b.publication_scope <> '' AND EXISTS (
                  SELECT FROM ingestion.source_scope s
                  WHERE (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision))))
        OFFSET 0
    )));

-- The exact proof is checked against organization_siren above the public
-- identity check. A different exercise may supply the displayed name.
CREATE OR REPLACE VIEW read_model.legal_unit_link AS
SELECT p.canonical_id, p.alias_id, d.claim_observation_id, d.decision_observation_id, d.reference_id,
       d.rule_version, d.method, p.canonical_observation_id, p.alias_observation_id, d.claimant_id AS legal_unit_id, d.subject_id AS organization_id
FROM knowledge.legal_unit_profile p
JOIN knowledge.identity_candidate d ON (d.claim_observation_id, d.decision_observation_id, d.reference_id) =
                                       (p.claim_id, p.proof_id, p.siren)
JOIN knowledge.legal_unit_selection selected ON (selected.siren, selected.observation_id) = (p.siren, p.claim_id)
CROSS JOIN LATERAL (
    SELECT FROM read_model.legal_unit_record u
    WHERE (u.entity_id, u.observation_id, u.siren) = (d.claimant_id, p.claim_id, p.siren)
    LIMIT 1
) receipt
CROSS JOIN LATERAL (
    SELECT FROM knowledge.organization_siren s
    WHERE (s.entity_id, s.observation_id, s.siren, s.purpose) = (d.subject_id, p.proof_id, p.siren, 'identity')
    LIMIT 1
) sponsor
WHERE (d.method, d.rule_version, d.state) = ('exact_legal_unit_siren', 1, 'confirmed')
  AND EXISTS (SELECT FROM read_model.identity item
              WHERE (item.entity_id, item.observation_id) = (d.claimant_id, p.claim_id) OFFSET 0)
  AND EXISTS (SELECT FROM read_model.published_identity item
              WHERE item.entity_id = d.subject_id OFFSET 0);

-- Resolve the registered alias once for the pair, independent of how many
-- exercises corroborate it. Each link still reads its exact public proofs.
CREATE OR REPLACE VIEW read_model.organization_registration_links AS
SELECT * FROM read_model.other_organization_registration_links
UNION ALL
SELECT pair.canonical_id, pair.alias_id, p.method, p.rule_version, p.reference_id,
       p.canonical_observation_id, p.alias_observation_id, 'insee:sirene' AS authority, p.reference_id AS identifier
FROM (SELECT DISTINCT canonical_id, alias_id FROM knowledge.legal_unit_profile) pair
CROSS JOIN LATERAL (
    SELECT read_model.equivalent_organization_anchor(pair.alias_id) AS id OFFSET 0
) anchor
CROSS JOIN LATERAL (
    SELECT * FROM read_model.legal_unit_identity_proof
    WHERE canonical_id = pair.canonical_id AND alias_id = pair.alias_id OFFSET 0
) p
WHERE anchor.id = pair.canonical_id;
