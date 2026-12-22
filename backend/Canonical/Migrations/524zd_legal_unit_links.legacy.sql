-- Restored installations also use this projection to read the stock.
CREATE OR REPLACE VIEW read_model.legal_unit AS
SELECT record.*
FROM read_model.legal_unit_record record
WHERE EXISTS (
    SELECT FROM read_model.legal_unit_directory active
    WHERE (active.entity_id, active.observation_id) = (record.entity_id, record.observation_id) OFFSET 0);

-- A competing assertion must still be found during reconciliation.
-- Only published_identity grants a public profile to a legal unit.
CREATE OR REPLACE VIEW read_model.identity AS
SELECT proof.entity_id, proof.kind, proof.display_name, proof.normalized_name, proof.observation_id,
       proof.source, proof.source_entity_id, proof.revision, proof.document_id, proof.identity_state
FROM read_model.identity_document_proof proof
JOIN read_model.projected_identity projected USING (entity_id)
WHERE (read_model.identity_source_proof_is_public(projected) OR EXISTS (
           SELECT FROM ingestion.organization_observation o
           JOIN ingestion.organization_siren_claim c USING (observation_id)
           WHERE o.observation_id = proof.observation_id AND o.organization_kind = 'legal_unit'
             AND c.purpose IN ('identity', 'candidate')))
  AND NOT EXISTS (SELECT FROM ingestion.observation_document linked
                  JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                  WHERE linked.observation_id = proof.observation_id)
  AND NOT EXISTS (SELECT FROM knowledge.superseded_edition old
                  WHERE old.source = proof.source AND old.revision = proof.revision);

CREATE VIEW knowledge.legal_unit_member_history AS
SELECT rule_version, claim_observation_id, decision_observation_id, subject_id, claimant_id AS alias_id
FROM knowledge.identity_candidate WHERE method = 'exact_legal_unit_siren' AND rule_version = 1;

CREATE VIEW knowledge.legal_unit_members AS
SELECT p.canonical_id, p.alias_id
FROM knowledge.legal_unit_profile p
JOIN knowledge.identity_candidate d ON (d.claim_observation_id, d.decision_observation_id, d.reference_id) =
                                        (p.claim_id, p.proof_id, p.siren)
WHERE (d.method, d.rule_version, d.state) = ('exact_legal_unit_siren', 1, 'confirmed');

INSERT INTO knowledge.identity_publication_proof_adapter
    (method, proof_view, neighbor_view, equivalent_organization, members_view, member_history_view)
VALUES ('exact_legal_unit_siren', 'read_model.legal_unit_identity_proof', 'read_model.legal_unit_identity_proof', true,
        'knowledge.legal_unit_members', 'knowledge.legal_unit_member_history');

-- Enumerate possible targets once. Each read still checks the current
-- public proof and the resolved anchor for the requested identity.
CREATE OR REPLACE VIEW read_model.search_alias AS
SELECT alias_id, canonical_id FROM (
    SELECT alias_id, canonical_id FROM knowledge.identity_publication_link
    UNION
    SELECT organization_alias_id, organization_anchor_id FROM knowledge.graph_documentary_position_pair
) candidates
WHERE NOT read_model.identity_link_excluded(canonical_id, alias_id);
