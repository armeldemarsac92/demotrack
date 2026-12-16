CREATE OR REPLACE FUNCTION knowledge.reconcile_dated_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
    withdrawn_key text DEFAULT NULL)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    touched text[];
BEGIN
    IF NOT EXISTS (SELECT FROM ingestion.position_observation WHERE batch_id = ANY(changed_batches)) THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF NOT EXISTS (SELECT FROM ingestion.position_observation WHERE mandate_basis IS NOT NULL) THEN
        RETURN;
    END IF;

    -- Include the previous edition: its lookup keys have already left the index.
    SELECT array_agg(DISTINCT jsonb_build_array(holder.normalized_name, role.effective_from)::text)
    INTO touched
    FROM ingestion.position_observation AS role
    JOIN ingestion.person_observation AS holder ON (holder.batch_id, holder.source_entity_id) =
        (role.batch_id, role.person_key)
    JOIN ingestion.organization_observation AS office ON (office.batch_id, office.source_entity_id) =
        (role.batch_id, role.organization_key)
    WHERE role.batch_id = ANY(changed_batches) AND role.effective_from IS NOT NULL
      AND (withdrawal_kind IS NULL
          OR (withdrawal_kind = 'document' AND EXISTS (
              SELECT FROM ingestion.batch AS batch JOIN ingestion.document AS doc ON doc.id = batch.document_id
              WHERE batch.id = role.batch_id AND doc.external_id = withdrawn_key))
          OR (withdrawal_kind = 'observation' AND EXISTS (
              SELECT FROM ingestion.observation AS item
              WHERE item.id IN (role.observation_id, holder.observation_id, office.observation_id)
                AND withdrawn_key IN (item.external_id, item.source_record_id))));
    IF touched IS NULL THEN
        RETURN;
    END IF;

    WITH anchors AS MATERIALIZED (
        -- An appointment or registry entry needs at least one potential
        -- exercise. Keep the full set for the bounded selection below.
        SELECT a.* FROM knowledge.mandate_input AS a
        WHERE a.block_value = ANY(touched) AND a.basis IN ('Appointment', 'Register')
          AND EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence AS peer
              JOIN ingestion.position_observation p ON p.observation_id = peer.observation_id
              WHERE p.mandate_basis = 'Exercise'
                AND (peer.visibility_scope, peer.target_kind, peer.block_kind, peer.block_value) =
                    ('public', 'episode', 'holder-day', a.block_value))
    ), pairs AS MATERIALIZED (
        SELECT a.observation_id AS claim, b.observation_id AS decision, a.person_id AS claimant, b.person_id AS subject,
               a.block_value AS scope,
               CASE WHEN count(*) OVER (PARTITION BY a.observation_id) = 1
                      AND count(*) OVER (PARTITION BY b.observation_id) = 1 THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM anchors AS a
        CROSS JOIN LATERAL (
            SELECT observation_id, count(*) OVER () AS targets
            FROM knowledge.reconciliation_candidates('public', 'episode',
                ARRAY[ROW('holder-day', a.block_value)::knowledge.reconciliation_block_key], a.observation_id::text)
        ) AS hit
        JOIN knowledge.mandate_input AS b ON b.observation_id = hit.observation_id
        WHERE hit.targets <= 20 AND b.basis = 'Exercise'
          AND knowledge.candidate_is_current('episode', a.observation_id, NULL)
          AND a.source <> b.source AND a.producer <> b.producer AND a.sha256 <> b.sha256 AND a.url <> b.url
          AND (CASE WHEN a.basis = 'Appointment' THEN a.holder = b.holder
                    ELSE a.name_parts = b.name_parts END)
          AND a.position_kind = b.position_kind AND a.role = b.role AND a.authorities && b.authorities
          AND a.effective_from = b.effective_from
          AND (a.basis = 'Register' OR (b.temporal_status = 'ended' AND a.observed_on <= b.observed_on))
    ), obsolete AS (
        UPDATE knowledge.identity_candidate AS link SET state = 'superseded', evaluated_at = clock_timestamp()
        WHERE link.method = 'dated_mandate' AND link.rule_version = 1 AND link.state <> 'superseded'
          AND link.competition_scope = ANY(touched)
          AND NOT EXISTS (SELECT FROM pairs WHERE (claim, decision) =
              (link.claim_observation_id, link.decision_observation_id))
    )
    INSERT INTO knowledge.identity_candidate AS link (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, method, competition_scope, state)
    SELECT claim, decision, claimant, subject, '', 1, 'dated_mandate', scope, state FROM pairs
    ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
    DO UPDATE SET state = EXCLUDED.state, evaluated_at = clock_timestamp()
    WHERE link.state <> EXCLUDED.state;
END;
$$;
