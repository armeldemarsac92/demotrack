-- The clean schema has no table of registered publication readers.
ALTER VIEW read_model.identity_exclusion_evidence RENAME TO identity_exclusion_evidence_before_person_records;
CREATE VIEW read_model.identity_exclusion_evidence AS
SELECT canonical_id, alias_id, method FROM read_model.identity_exclusion_evidence_before_person_records
UNION ALL
SELECT canonical_id, alias_id, method FROM read_model.person_record_evidence;

ALTER VIEW read_model.directory_alias_candidate RENAME TO directory_alias_before_person_records;
CREATE VIEW read_model.directory_alias_candidate AS
SELECT alias_id FROM read_model.directory_alias_before_person_records
UNION ALL
SELECT subject_id FROM knowledge.identity_candidate
WHERE method = 'corroborated_person_records' AND rule_version = 1 AND state = 'confirmed';

ALTER VIEW read_model.search_alias RENAME TO search_alias_before_person_records;
CREATE VIEW read_model.search_alias AS
SELECT alias_id, canonical_id FROM read_model.search_alias_before_person_records
UNION ALL
SELECT alias_id, canonical_id FROM read_model.person_record_evidence;
