INSERT INTO knowledge.identity_resolution_rule
    (method, rule_version, claimant_competition, require_distinct_documents)
VALUES ('organization_presence', 1, 'all', true);
INSERT INTO knowledge.identity_publication_proof_adapter
    (method, proof_view, neighbor_view, direct_rule_version, equivalent_organization)
VALUES ('organization_presence', 'read_model.organization_presence_evidence',
        'read_model.organization_presence_evidence', 1, true);
