INSERT INTO knowledge.identity_resolution_rule
    (method, rule_version, claimant_competition, require_distinct_documents)
VALUES ('corroborated_person_records', 1, 'matching_scope', true);

INSERT INTO knowledge.identity_publication_proof_adapter (method, proof_view, neighbor_view, direct_rule_version)
VALUES ('corroborated_person_records', 'read_model.person_record_evidence', 'read_model.person_record_evidence', 1);
