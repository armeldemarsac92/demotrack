ALTER VIEW read_model.equivalent_organization_evidence RENAME TO other_organization_evidence;
CREATE VIEW read_model.equivalent_organization_evidence AS
SELECT * FROM read_model.other_organization_evidence
UNION ALL
SELECT canonical_id, alias_id FROM read_model.legal_unit_identity_proof;

ALTER VIEW read_model.identity_exclusion_evidence RENAME TO identity_exclusion_before_legal_units;
CREATE VIEW read_model.identity_exclusion_evidence AS
SELECT * FROM read_model.identity_exclusion_before_legal_units
UNION ALL
SELECT canonical_id, alias_id, method FROM read_model.legal_unit_identity_proof;

-- Enumerate possible targets once. Each read still checks the current
-- public proof and the resolved anchor for the requested identity.
CREATE OR REPLACE VIEW read_model.search_alias AS
SELECT alias_id, canonical_id FROM (
    SELECT alias_id, canonical_id FROM knowledge.confirmed_identity_pair WHERE method <> 'exact_legal_unit_siren'
    UNION
    SELECT alias_id, canonical_id FROM knowledge.legal_unit_profile
) candidates
WHERE NOT read_model.identity_link_excluded(canonical_id, alias_id);
