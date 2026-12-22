-- Candidate offices only. GraphIdentityReads resolves and verifies every
-- candidate once in the transaction before following any of its edges.
CREATE VIEW read_model.graph_organization_office AS
SELECT canonical_id, alias_id FROM knowledge.confirmed_identity_pair
WHERE method <> 'exact_legal_unit_siren'
UNION ALL
SELECT canonical_id, alias_id FROM knowledge.legal_unit_profile;
