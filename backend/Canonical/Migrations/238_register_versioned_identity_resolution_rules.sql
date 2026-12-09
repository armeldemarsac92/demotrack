-- Keep concurrent workers on the previous constraints until every rule is registered.
SELECT pg_advisory_xact_lock(501794120947239668);

CREATE TABLE knowledge.identity_resolution_rule (
    method text NOT NULL CHECK (btrim(method) <> ''),
    rule_version integer NOT NULL,
    claimant_competition text NOT NULL CHECK (claimant_competition IN (
        'all', 'matching_scope', 'matching_scope_or_unscoped'
    )),
    referenced_evidence_basis text CHECK (btrim(referenced_evidence_basis) <> ''),
    unreferenced_evidence_basis text CHECK (btrim(unreferenced_evidence_basis) <> ''),
    PRIMARY KEY (method, rule_version),
    CHECK ((referenced_evidence_basis IS NULL) = (unreferenced_evidence_basis IS NULL))
);

INSERT INTO knowledge.identity_resolution_rule (
    method, rule_version, claimant_competition, referenced_evidence_basis, unreferenced_evidence_basis
) VALUES
    ('nominal_document', 1, 'matching_scope_or_unscoped', 'document_reference', 'independent_appointment'),
    ('nominal_document', 2, 'matching_scope_or_unscoped', 'document_reference', 'independent_appointment'),
    ('exact_provider_id', 1, 'all', NULL, NULL),
    ('exact_legal_unit_siren', 1, 'all', NULL, NULL),
    ('senate_biography_mandates', 1, 'all', NULL, NULL),
    ('exact_hatvp_parliament_declaration', 1, 'matching_scope', NULL, NULL),
    ('government_appointment', 1, 'matching_scope', NULL, NULL),
    ('documented_lobbying_career', 1, 'matching_scope', NULL, NULL),
    ('official_position_affiliation', 1, 'matching_scope', NULL, NULL),
    ('named_document_citation', 1, 'matching_scope', NULL, NULL);

-- The old constraints named methods but admitted historical positive versions.
-- Keep those archived versions under the same formerly method-wide policy.
WITH historical AS (
    SELECT method, rule_version FROM knowledge.identity_candidate
    UNION
    SELECT method, rule_version FROM knowledge.identity_resolution_transition
)
INSERT INTO knowledge.identity_resolution_rule (
    method, rule_version, claimant_competition, referenced_evidence_basis, unreferenced_evidence_basis
)
SELECT historical.method, historical.rule_version, rule.claimant_competition,
       rule.referenced_evidence_basis, rule.unreferenced_evidence_basis
FROM historical
CROSS JOIN LATERAL (
    SELECT claimant_competition, referenced_evidence_basis, unreferenced_evidence_basis
    FROM knowledge.identity_resolution_rule AS policy
    WHERE policy.method = historical.method
    ORDER BY policy.rule_version DESC LIMIT 1
) AS rule
ON CONFLICT (method, rule_version) DO NOTHING;

-- A historical version can predate the positive version convention.
ALTER TABLE knowledge.identity_resolution_rule
    ADD CONSTRAINT identity_resolution_new_rule_version_check CHECK (rule_version > 0) NOT VALID;

ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD FOREIGN KEY (method, rule_version) REFERENCES knowledge.identity_resolution_rule (method, rule_version),
    ADD FOREIGN KEY (claim_observation_id) REFERENCES ingestion.observation (id),
    ADD FOREIGN KEY (decision_observation_id) REFERENCES ingestion.observation (id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    DROP CONSTRAINT identity_resolution_transition_evidence_basis_check,
    ADD FOREIGN KEY (method, rule_version) REFERENCES knowledge.identity_resolution_rule (method, rule_version);

CREATE FUNCTION knowledge.validate_identity_transition_basis() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.identity_resolution_rule AS rule
        WHERE (rule.method, rule.rule_version) = (NEW.method, NEW.rule_version)
          AND NEW.evidence_basis IN (rule.referenced_evidence_basis, rule.unreferenced_evidence_basis)
    ) THEN
        RAISE EXCEPTION 'Invalid evidence basis for identity rule % version %', NEW.method, NEW.rule_version
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER validate_identity_transition_basis
BEFORE INSERT OR UPDATE OF method, rule_version, evidence_basis ON knowledge.identity_resolution_transition
FOR EACH ROW WHEN (NEW.evidence_basis IS NOT NULL)
EXECUTE FUNCTION knowledge.validate_identity_transition_basis();

CREATE FUNCTION knowledge.keep_used_identity_rule_version() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE (decision.method, decision.rule_version) = (OLD.method, OLD.rule_version)
    ) OR EXISTS (
        SELECT FROM knowledge.identity_resolution_transition AS event
        WHERE (event.method, event.rule_version) = (OLD.method, OLD.rule_version)
    ) THEN
        RAISE EXCEPTION 'Register a new identity rule version to change % version %', OLD.method, OLD.rule_version
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER keep_used_identity_rule_version
BEFORE UPDATE ON knowledge.identity_resolution_rule
FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*)
EXECUTE FUNCTION knowledge.keep_used_identity_rule_version();
