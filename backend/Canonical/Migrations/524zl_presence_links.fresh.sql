CREATE OR REPLACE VIEW read_model.equivalent_organization_evidence AS
SELECT * FROM read_model.other_organization_evidence
UNION ALL
SELECT canonical_id, alias_id FROM read_model.legal_unit_identity_proof
UNION ALL
SELECT canonical_id, alias_id FROM read_model.organization_presence_evidence;

CREATE OR REPLACE VIEW read_model.identity_exclusion_evidence AS
SELECT * FROM read_model.identity_exclusion_before_legal_units
UNION ALL
SELECT canonical_id, alias_id, method FROM read_model.legal_unit_identity_proof
UNION ALL
SELECT canonical_id, alias_id, method FROM read_model.organization_presence_evidence;
