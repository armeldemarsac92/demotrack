CREATE INDEX projected_nominal_decision_name_idx
    ON read_model.projected_nominal_decision (normalized_name);
CREATE INDEX identity_reference_claim_name_idx
    ON knowledge.identity_reference_claim (normalized_name);
