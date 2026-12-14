-- The historical publisher recorded the exact witness, its dependencies and
-- its fingerprint. Replaying a source must not start another employer search.
CREATE FUNCTION knowledge.rebuild_lobbying_proofs(rebuilt_source text)
RETURNS boolean LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    lost knowledge.identity_candidate[];
    repairs uuid[];
    changed uuid[];
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN false;
    END IF;
    -- Rebuild a career with its holder's edition, not for each source
    -- mentioned in a supporting document.
    IF NOT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        JOIN knowledge.identity AS holder ON holder.id = decision.claimant_id
        WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
          AND holder.source = rebuilt_source
    ) THEN
        RETURN false;
    END IF;

    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF knowledge.lobbying_career_publication_pending() THEN
        RETURN false;
    END IF;

    -- The public proof checks the latest transition, the complete witness
    -- and, when needed, the companion link to the registry person.
    WITH checked_proofs AS MATERIALIZED (
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id
        FROM read_model.visible_lobbying_identity_link AS proof
        JOIN knowledge.identity AS holder ON holder.id = proof.canonical_id
        WHERE holder.source = rebuilt_source
    )
    SELECT array_agg(decision) FILTER (WHERE proof.alias_id IS NULL),
           array_agg(DISTINCT decision.subject_id) FILTER (
               WHERE proof.alias_id IS NOT NULL AND (link.alias_id IS NULL OR anchor.alias_id IS NULL))
    INTO lost, repairs
    FROM knowledge.identity_candidate AS decision
    JOIN knowledge.identity AS owner ON owner.id = decision.claimant_id AND owner.source = rebuilt_source
    LEFT JOIN checked_proofs AS proof
      ON (proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id) =
         (decision.claimant_id, decision.subject_id, decision.claim_observation_id, decision.decision_observation_id)
    LEFT JOIN knowledge.identity_publication_link AS link
      ON (link.canonical_id, link.alias_id, link.method) = (decision.claimant_id, decision.subject_id, decision.method)
    LEFT JOIN knowledge.identity_publication_anchor AS anchor ON anchor.alias_id = decision.subject_id
    WHERE (decision.method, decision.rule_version, decision.state) = ('documented_lobbying_career', 1, 'confirmed');

    -- Acceptance may advance while a different source is being checked.
    IF knowledge.lobbying_career_publication_pending() THEN
        RETURN false;
    END IF;
    IF lost IS NOT NULL THEN
        WITH retired AS (
            UPDATE knowledge.identity_candidate AS decision
            SET state = 'superseded', evaluated_at = clock_timestamp()
            FROM unnest(lost) AS prior
            WHERE (decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id) =
                  (prior.method, prior.rule_version, prior.claim_observation_id, prior.decision_observation_id)
              AND decision.state = 'confirmed'
            RETURNING decision.*
        ), recorded AS (
            INSERT INTO knowledge.identity_resolution_transition (
                claim_observation_id, decision_observation_id, rule_version, method,
                previous_state, current_state, evidence_basis, origin)
            SELECT claim_observation_id, decision_observation_id, rule_version, method,
                   'confirmed', state, rule.referenced_evidence_basis, 'rebuild_repair'
            FROM retired JOIN knowledge.identity_resolution_rule AS rule USING (method, rule_version)
        )
        SELECT array_agg(DISTINCT subject_id) INTO changed FROM retired;

        DELETE FROM knowledge.lobbying_documented_identity_link WHERE alias_id = ANY(changed);
        PERFORM knowledge.reconcile_graph_documentary_position_pairs(changed);
        INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
        SELECT unnest(changed) ORDER BY 1 ON CONFLICT DO NOTHING;
    END IF;
    IF repairs IS NOT NULL THEN
        PERFORM knowledge.refresh_identity_publication(repairs);
    END IF;
    RETURN true;
END;
$$;
