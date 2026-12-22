-- Publication is derived from the exact selected receipt and at least one
-- current sponsor. An admission can supersede an edition before its event
-- reaches the projector. Recheck both the edition and withdrawals on reads.
CREATE VIEW read_model.legal_unit_directory AS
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
          AND ((b.publication_scope = '' AND EXISTS (
                  SELECT FROM knowledge.source_projection current
                  WHERE (current.source, current.revision) = (b.source, b.revision)))
              OR (b.publication_scope <> '' AND EXISTS (
                  SELECT FROM ingestion.source_scope s
                  WHERE (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision))))
        OFFSET 0
    )));

CREATE OR REPLACE VIEW read_model.published_identity AS
SELECT i.*
FROM read_model.identity i
WHERE CASE WHEN i.kind = 'organization' AND EXISTS (
    SELECT FROM ingestion.organization_observation o
    WHERE o.observation_id = i.observation_id AND o.organization_kind = 'legal_unit')
    THEN EXISTS (
        SELECT FROM read_model.legal_unit_directory active
        WHERE (active.observation_id, active.entity_id) = (i.observation_id, i.entity_id) OFFSET 0)
    ELSE read_model.observation_is_published(i.observation_id) END;

DROP FUNCTION read_model.search_registration(bigint,text);
DROP FUNCTION read_model.search_contract_organizations(text,text,uuid,integer);
DROP FUNCTION read_model.search_contract_party(text,text);
DROP FUNCTION read_model.source_document_scoped_proof_is_public(bigint,text);

CREATE TABLE knowledge.legal_unit_profile (
    claim_id bigint NOT NULL REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    proof_id bigint NOT NULL REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    siren text NOT NULL,
    canonical_id uuid NOT NULL REFERENCES knowledge.identity,
    alias_id uuid NOT NULL REFERENCES knowledge.identity,
    canonical_observation_id bigint NOT NULL,
    alias_observation_id bigint NOT NULL,
    PRIMARY KEY (claim_id, proof_id)
);

CREATE INDEX legal_unit_profile_root ON knowledge.legal_unit_profile (canonical_id);
CREATE INDEX legal_unit_profile_alias ON knowledge.legal_unit_profile (alias_id);
CREATE INDEX legal_unit_profile_siren ON knowledge.legal_unit_profile (siren);

-- Use the same edges for the exclusion walk and the directory. The walk
-- must read the raw endpoints before excluded paths are removed.
-- This exact organization proof is itself a current sponsor of the
-- checked record. No unrelated contract or declaration can replace it.
CREATE VIEW read_model.legal_unit_link AS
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
              WHERE (item.entity_id, item.observation_id) = (d.subject_id, p.proof_id) OFFSET 0);

CREATE VIEW read_model.legal_unit_identity_proof AS
SELECT canonical_id, alias_id, claim_observation_id, decision_observation_id, reference_id,
       rule_version, method, canonical_observation_id, alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.legal_unit_link;

CREATE VIEW read_model.legal_unit_identity_evidence AS
SELECT legal_unit_id, organization_id, reference_id AS siren, claim_observation_id AS legal_unit_observation_id,
       decision_observation_id AS organization_observation_id
FROM read_model.legal_unit_link
WHERE NOT read_model.identity_link_excluded(canonical_id, alias_id);

CREATE OR REPLACE VIEW read_model.lobbying_legal_unit_identity_evidence AS
SELECT legal_unit_id AS canonical_id, organization_id AS alias_id,
       legal_unit_observation_id AS canonical_observation_id,
       organization_observation_id AS alias_observation_id, siren
FROM read_model.legal_unit_identity_evidence;

ALTER VIEW read_model.organization_registration_links RENAME TO other_organization_registration_links;
CREATE VIEW read_model.organization_registration_links AS
SELECT * FROM read_model.other_organization_registration_links
UNION ALL
SELECT p.canonical_id, p.alias_id, p.method, p.rule_version, p.reference_id,
       p.canonical_observation_id, p.alias_observation_id, 'insee:sirene' AS authority, p.reference_id AS identifier
FROM read_model.legal_unit_identity_proof p
WHERE read_model.equivalent_organization_anchor(p.alias_id) = p.canonical_id;
