-- Rebuild the links already decided by the historical reader. A replay may
-- invalidate a decision, but cannot admit a new document or confirm a new pair.
CREATE FUNCTION knowledge.rebuild_document_citations(rebuilt_source text)
RETURNS boolean LANGUAGE plpgsql AS $$
BEGIN
    IF to_regclass('knowledge.named_document_citation_candidate') IS NULL OR NOT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        JOIN knowledge.identity AS claimant ON claimant.id = decision.claimant_id
        WHERE (decision.method, decision.rule_version) = ('named_document_citation', 1)
          AND claimant.source = rebuilt_source
    ) THEN
        RETURN false;
    END IF;

    PERFORM pg_advisory_xact_lock(501794120947239668);

    -- Include decisions whose last supporting citation has disappeared.
    WITH current_proofs AS MATERIALIZED (
        -- A third-party link can change the preferred anchor without
        -- changing the two observations, their identities or the citation.
        SELECT coalesce(prior.claimant_id, proof.claimant_id) AS claimant_id,
               coalesce(prior.subject_id, proof.subject_id) AS subject_id,
               coalesce(prior.claim_observation_id, proof.claim_observation_id) AS claim_observation_id,
               coalesce(prior.decision_observation_id, proof.decision_observation_id) AS decision_observation_id,
               proof.reference_id
        FROM knowledge.named_document_citation_candidate AS proof
        LEFT JOIN knowledge.identity_candidate AS prior
          ON (prior.method, prior.rule_version, prior.state) = ('named_document_citation', 1, 'confirmed')
         AND (prior.subject_id, prior.claimant_id, prior.decision_observation_id,
              prior.claim_observation_id, prior.reference_id) =
             (proof.claimant_id, proof.subject_id, proof.claim_observation_id,
              proof.decision_observation_id, proof.reference_id)
    ), checked AS (
        SELECT decision.claim_observation_id, decision.decision_observation_id,
               CASE WHEN proof.subject_id IS NULL THEN 'superseded'
                    -- One anchor may support several aliases. Two anchors for the
                    -- same alias or an alias used as an anchor cannot be resolved.
                    WHEN EXISTS (
                        SELECT FROM current_proofs AS other
                        WHERE (other.subject_id = proof.subject_id AND other.claimant_id <> proof.claimant_id)
                           OR other.claimant_id = proof.subject_id OR other.subject_id = proof.claimant_id
                    ) THEN 'ambiguous'
                    ELSE 'confirmed' END AS state
        FROM knowledge.identity_candidate AS decision
        LEFT JOIN current_proofs AS proof USING (
            claimant_id, subject_id, claim_observation_id, decision_observation_id, reference_id)
        WHERE (decision.method, decision.rule_version, decision.state) = ('named_document_citation', 1, 'confirmed')
    ), retired AS (
        UPDATE knowledge.identity_candidate AS decision
        SET state = checked.state, evaluated_at = clock_timestamp()
        FROM checked
        WHERE (decision.method, decision.rule_version) = ('named_document_citation', 1)
          AND (decision.claim_observation_id, decision.decision_observation_id) =
              (checked.claim_observation_id, checked.decision_observation_id)
          AND checked.state <> 'confirmed'
        RETURNING decision.*
    )
    INSERT INTO knowledge.identity_resolution_transition (
        claim_observation_id, decision_observation_id, rule_version, method, previous_state, current_state,
        evidence_basis, origin)
    SELECT claim_observation_id, decision_observation_id, rule_version, method, 'confirmed', state,
           rule.referenced_evidence_basis, 'rebuild_repair'
    FROM retired JOIN knowledge.identity_resolution_rule AS rule USING (method, rule_version);

    -- Rebuild a missing link or anchor even when the decision did not change.
    PERFORM knowledge.refresh_identity_publication(ARRAY(
        SELECT DISTINCT subject_id FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('named_document_citation', 1, 'confirmed')
    ));
    RETURN true;
END;
$$;
