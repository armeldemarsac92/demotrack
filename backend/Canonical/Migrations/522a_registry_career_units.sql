-- Keep the common arbitration and history writer. The optional scope restricts
-- retirement of missing proposals to the anchors proved to be in this unit.
CREATE FUNCTION knowledge.record_career_changes(rule text, pairs knowledge.career_pair[], reason text, anchors uuid[])
RETURNS TABLE(transition_id bigint, actor_id bigint, person_id bigint)
LANGUAGE sql VOLATILE SET jit = off AS $$
    WITH proposals AS (
        SELECT p.*,
               CASE WHEN count(*) OVER (PARTITION BY alias) = 1 AND valid
                      AND (scope IS NULL OR count(*) OVER (PARTITION BY anchor, scope) = 1)
                      AND NOT EXISTS (SELECT FROM unnest(pairs) other WHERE other.alias = p.anchor OR other.anchor = p.alias)
                    THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM unnest(pairs) p
    ), prior AS (
        SELECT d.*, latest.proof_fingerprint AS fingerprint
        FROM knowledge.identity_candidate d
        LEFT JOIN LATERAL (
            SELECT id, proof_fingerprint FROM knowledge.identity_resolution_transition AS t
            WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
                  (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
            ORDER BY id DESC LIMIT 1
        ) latest ON true
        WHERE d.method = rule AND d.rule_version = 1 AND d.state <> 'superseded'
          AND (anchors IS NULL OR d.claimant_id = ANY(anchors))
          AND (rule <> 'documented_lobbying_career' OR EXISTS (
               SELECT FROM knowledge.registry_decision AS active
               WHERE active.transition_id = latest.id))
    ), changed AS MATERIALIZED (
        SELECT coalesce(actor, claim_observation_id) AS claim, coalesce(person, decision_observation_id) AS decision,
               coalesce(anchor, claimant_id) AS claimant, coalesce(alias, subject_id) AS subject,
               coalesce(p.reference_id, d.reference_id) AS reference_id, p.fingerprint, p.scope, d.state AS before,
               coalesce(p.state, 'superseded') AS after
        FROM proposals p FULL JOIN prior d ON (actor, person) = (claim_observation_id, decision_observation_id)
        WHERE (p.state, p.fingerprint) IS DISTINCT FROM (d.state, d.fingerprint)
    ), decisions AS (
        INSERT INTO knowledge.identity_candidate (
            method, rule_version, claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, competition_scope, state)
        SELECT rule, 1, claim, decision, claimant, subject, reference_id, scope, after FROM changed
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
        DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id,
                      competition_scope = EXCLUDED.competition_scope, evaluated_at = clock_timestamp()
        RETURNING claim_observation_id, decision_observation_id
    )
    INSERT INTO knowledge.identity_resolution_transition (
        method, rule_version, claim_observation_id, decision_observation_id, previous_state, current_state,
        proof_fingerprint, origin)
    SELECT rule, 1, claim, decision, before, after, fingerprint, reason
    FROM changed JOIN decisions ON (claim_observation_id, decision_observation_id) = (claim, decision)
    RETURNING id, claim_observation_id, decision_observation_id;
$$;

CREATE OR REPLACE FUNCTION knowledge.record_career_changes(rule text, pairs knowledge.career_pair[], reason text)
RETURNS TABLE(transition_id bigint, actor_id bigint, person_id bigint)
LANGUAGE sql VOLATILE SET jit = off AS $$
    SELECT * FROM knowledge.record_career_changes(rule, pairs, reason, NULL);
$$;

-- A former office may lose its signed appointment, leaving only the active
-- career decision to identify the work that must be retired on the next pass.
CREATE VIEW knowledge.registry_career_review_key AS
SELECT CASE WHEN candidate.method = 'dated_mandate' THEN candidate.subject_id
            ELSE candidate.claimant_id END AS anchor
FROM knowledge.identity_candidate candidate
JOIN ingestion.position_observation former ON former.observation_id =
    CASE WHEN candidate.method = 'dated_mandate' THEN candidate.decision_observation_id
         ELSE candidate.claim_observation_id END
WHERE candidate.method IN ('dated_mandate', 'nominal_document') AND candidate.state = 'confirmed'
  AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended'
  AND EXISTS (
      SELECT FROM ingestion.position_observation role
      WHERE (role.batch_id, role.person_key) = (former.batch_id, former.person_key)
        AND role.position_kind = 'professional_affiliation'
        AND role.temporal_status IN ('planned', 'observed_current'))
UNION
SELECT claimant_id FROM knowledge.identity_candidate
WHERE method = 'signed_mandate_employment' AND rule_version = 1 AND state <> 'superseded';

-- The supporting office is on opposite sides in the two appointment
-- formats. Include decisions that have just lost confirmation as well.
CREATE VIEW knowledge.changed_registry_career_anchor AS
SELECT DISTINCT CASE WHEN candidate.method = 'dated_mandate' THEN candidate.subject_id
                     ELSE candidate.claimant_id END AS anchor
FROM knowledge.identity_candidate candidate
JOIN ingestion.position_observation former ON former.observation_id =
    CASE WHEN candidate.method = 'dated_mandate' THEN candidate.decision_observation_id
         ELSE candidate.claim_observation_id END
WHERE candidate.changed_in = pg_current_xact_id_if_assigned()
  AND candidate.method IN ('dated_mandate', 'nominal_document')
  AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended'
UNION
SELECT review.anchor FROM knowledge.registry_career_review_key review
JOIN knowledge.changed_person_link changed ON changed.entity_id = review.anchor
WHERE changed.method = 'identity_exclusion';

CREATE FUNCTION knowledge.recheck_registry_career_units(reason text, anchors uuid[]) RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    rule constant text := 'signed_mandate_employment';
    selected uuid[] := anchors;
    evidence_rows knowledge.registry_career_input[] := '{}';
BEGIN
    IF anchors IS NOT NULL AND cardinality(anchors) = 0 THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF NOT EXISTS (SELECT FROM knowledge.identity_candidate WHERE method = rule AND state <> 'superseded')
       AND NOT EXISTS (SELECT FROM knowledge.identity_candidate
                       WHERE method IN ('dated_mandate', 'nominal_document') AND state = 'confirmed') THEN RETURN; END IF;

    -- All the competitors of one pair are indivisible. Expand only along
    -- attested pairs (in both directions), including those being retired.
    SELECT coalesce(array_agg(r), '{}') INTO evidence_rows FROM knowledge.registry_career_input r;
    IF anchors IS NOT NULL THEN
        WITH RECURSIVE pairs AS MATERIALIZED (
            SELECT anchor, representative AS alias FROM unnest(evidence_rows)
            UNION SELECT anchor, witness FROM unnest(evidence_rows) WHERE anchor <> witness
            UNION SELECT claimant_id, subject_id FROM knowledge.identity_candidate
                  WHERE method = rule AND rule_version = 1 AND state <> 'superseded'
        ), connected(id) AS (
            SELECT unnest(anchors)
            UNION
            SELECT CASE WHEN p.anchor = c.id THEN p.alias ELSE p.anchor END
            FROM connected c JOIN pairs p ON c.id IN (p.anchor, p.alias)
        )
        SELECT array_agg(id) INTO selected FROM connected;
    END IF;

    WITH witnesses AS MATERIALIZED (
        SELECT r AS evidence, r.anchor, r.actor, r.siren, endpoint.*
        FROM unnest(evidence_rows) AS r
        CROSS JOIN LATERAL (
            SELECT r.representative AS alias, r.representative_proof AS person
            UNION ALL SELECT r.witness, r.witness_proof WHERE r.anchor <> r.witness
        ) AS endpoint
        WHERE selected IS NULL OR r.anchor = ANY(selected)
    ), proposals AS (
        SELECT anchor, actor, alias, person, 'siren:' || min(siren) AS reference_id,
               sha256(convert_to(jsonb_agg(DISTINCT to_jsonb(evidence) ORDER BY to_jsonb(evidence))::text, 'UTF8')) AS fingerprint,
               NULL::text AS scope, count(DISTINCT siren) = 1 AS valid
        FROM witnesses w GROUP BY anchor, actor, alias, person
    )
    INSERT INTO knowledge.career_support(transition_id, evidence)
    SELECT t.transition_id, w.evidence
    FROM knowledge.record_career_changes(rule, ARRAY(SELECT ROW(p.*)::knowledge.career_pair FROM proposals p), reason, selected) AS t
    JOIN witnesses w ON (t.actor_id, t.person_id) = (w.actor, w.person);
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.recheck_registry_careers(reason text) RETURNS void
LANGUAGE sql VOLATILE SET jit = off AS $$
    SELECT knowledge.recheck_registry_career_units(reason, NULL);
$$;

CREATE OR REPLACE FUNCTION knowledge.reconcile_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
    withdrawn_key text DEFAULT NULL) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_dated_mandates(changed_batches, withdrawal_kind, withdrawn_key);
    IF NOT EXISTS (
        SELECT FROM ingestion.position_observation
        WHERE batch_id = ANY(changed_batches) AND position_kind IN
            ('ministerial_cabinet','professional_affiliation','institutional_relations','lobbying_representative','registered_management')
        UNION ALL
        SELECT FROM ingestion.legal_unit_observation WHERE batch_id = ANY(changed_batches)
        UNION ALL
        SELECT FROM ingestion.nominal_decision_observation WHERE batch_id = ANY(changed_batches)
            AND decision_kind = 'nomination' AND cabinet_issuer IS NOT NULL
    ) THEN
        PERFORM knowledge.recheck_registry_career_units(
            CASE WHEN withdrawal_kind IS NULL THEN 'observation_batch' ELSE 'withdrawal' END,
            ARRAY(SELECT anchor FROM knowledge.changed_registry_career_anchor));
        RETURN;
    END IF;
    PERFORM knowledge.recheck_registry_careers(
        CASE WHEN withdrawal_kind IS NULL THEN 'observation_batch' ELSE 'withdrawal' END);
END;
$$;
