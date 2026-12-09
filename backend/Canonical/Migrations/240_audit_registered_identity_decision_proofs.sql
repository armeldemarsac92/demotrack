CREATE TABLE knowledge.identity_decision_proof_adapter (
    method text NOT NULL,
    rule_version integer NOT NULL,
    proof_view regclass NOT NULL,
    PRIMARY KEY (method, rule_version),
    FOREIGN KEY (method, rule_version) REFERENCES knowledge.identity_resolution_rule (method, rule_version)
);

-- A rule's proof view identifies both entities and the exact observations it validated.
CREATE VIEW read_model.assemblee_identity_decision_proof AS
SELECT proof.claimant_id AS canonical_id, proof.subject_id AS alias_id,
       proof.claim_observation_id AS canonical_observation_id, proof.decision_observation_id AS alias_observation_id
FROM knowledge.exact_identity_candidates('exact_provider_id', 1, NULL) AS proof
JOIN knowledge.identity_candidate AS decision
    USING (claimant_id, subject_id, claim_observation_id, decision_observation_id, reference_id)
WHERE (decision.method, decision.rule_version, decision.state) = ('exact_provider_id', 1, 'confirmed');

-- Government proof must match the declaration, including when a JORF companion is public.
CREATE VIEW read_model.government_identity_decision_proof AS
SELECT proof.canonical_id, proof.hatvp_id AS alias_id,
       proof.dila_observation_id AS canonical_observation_id,
       proof.hatvp_declaration_observation_id AS alias_observation_id
FROM read_model.government_identity_proof_evidence AS proof;

CREATE VIEW read_model.lobbying_identity_decision_proof AS
SELECT proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id
FROM knowledge.identity_publication_link AS projected
CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(projected.canonical_id, projected.alias_id) AS proof
WHERE projected.method = 'documented_lobbying_career'
  AND proof.method IN ('documented_parliamentary_career', 'lobbying_documented_management', 'lobbying_documented_cabinet')
  AND read_model.identity_link_allows_publication(projected.canonical_id, projected.alias_id);

INSERT INTO knowledge.identity_decision_proof_adapter (method, rule_version, proof_view) VALUES
    ('nominal_document', 2, 'read_model.nominal_identity_publication_proof'),
    ('exact_provider_id', 1, 'read_model.assemblee_identity_decision_proof'),
    ('exact_hatvp_parliament_declaration', 1, 'read_model.hatvp_parliament_identity_link_evidence'),
    ('government_appointment', 1, 'read_model.government_identity_decision_proof'),
    ('exact_legal_unit_siren', 1, 'read_model.lobbying_legal_unit_identity_evidence'),
    ('senate_biography_mandates', 1, 'read_model.senate_biography_identity_link_evidence'),
    ('official_position_affiliation', 1, 'read_model.official_position_affiliation_link_evidence'),
    ('named_document_citation', 1, 'read_model.named_document_citation_link_evidence'),
    ('documented_lobbying_career', 1, 'read_model.lobbying_identity_decision_proof');

CREATE FUNCTION read_model.identity_decision_proof_gaps()
RETURNS TABLE (method text, rule_version integer, reason text, count bigint)
LANGUAGE plpgsql STABLE AS $$
DECLARE
    rule record;
BEGIN
    FOR rule IN
        SELECT candidate.method, candidate.rule_version, proof.oid::regclass AS proof_view, count(*) AS confirmed_count
        FROM knowledge.identity_candidate AS candidate
        LEFT JOIN knowledge.identity_decision_proof_adapter AS adapter
            ON (adapter.method, adapter.rule_version) = (candidate.method, candidate.rule_version)
        LEFT JOIN pg_catalog.pg_class AS proof ON proof.oid = adapter.proof_view AND proof.relkind = 'v'
            AND 4 = (
                SELECT count(*) FROM pg_catalog.pg_attribute AS column_info
                WHERE column_info.attrelid = proof.oid AND column_info.attnum > 0 AND NOT column_info.attisdropped
                  AND (column_info.attname, column_info.atttypid) IN (
                      ('canonical_id', 'uuid'::regtype), ('alias_id', 'uuid'::regtype),
                      ('canonical_observation_id', 'bigint'::regtype), ('alias_observation_id', 'bigint'::regtype)
                  )
            )
        WHERE candidate.state = 'confirmed'
        GROUP BY candidate.method, candidate.rule_version, proof.oid
    LOOP
        IF rule.proof_view IS NULL THEN
            RETURN QUERY SELECT rule.method, rule.rule_version, 'proof_check_missing'::text, rule.confirmed_count;
        ELSE
            RETURN QUERY EXECUTE format($check$
                SELECT $1::text, $2::integer, 'current_proof_missing'::text, count(*)
                FROM knowledge.identity_candidate AS candidate
                WHERE (candidate.method, candidate.rule_version, candidate.state) = ($1, $2, 'confirmed')
                  AND NOT EXISTS (
                      SELECT FROM %s AS proof
                      WHERE (proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id) =
                            (candidate.claimant_id, candidate.subject_id, candidate.claim_observation_id, candidate.decision_observation_id)
                  )
                HAVING count(*) > 0
            $check$, rule.proof_view) USING rule.method, rule.rule_version;
        END IF;
    END LOOP;
END;
$$;
