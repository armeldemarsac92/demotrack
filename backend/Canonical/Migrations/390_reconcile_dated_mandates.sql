-- The original title and dates remain on the observation. Only a mapping
-- that established the mandate, its authority and day may supply these keys.
ALTER TABLE ingestion.person_observation ADD COLUMN IF NOT EXISTS normalized_name_parts text[]
    CHECK (cardinality(normalized_name_parts) = 2);
ALTER TABLE ingestion.position_observation
    ADD COLUMN mandate_basis text,
    ADD COLUMN mandate_role text,
    ADD COLUMN mandate_authorities text[],
    ADD CONSTRAINT mandate_evidence_complete CHECK (
        CASE WHEN mandate_basis IS NULL THEN mandate_role IS NULL AND mandate_authorities IS NULL
        ELSE mandate_basis IN ('Appointment', 'Register', 'Exercise')
            AND coalesce(btrim(mandate_role), '') <> '' AND coalesce(cardinality(mandate_authorities), 0) > 0
            AND array_position(mandate_authorities, NULL) IS NULL AND NOT '' = ANY(mandate_authorities)
            AND temporal_status <> 'planned' AND effective_from IS NOT NULL
            AND (effective_to IS NULL OR effective_from < effective_to)
        END) NOT VALID;
CREATE INDEX mandate_batch_idx ON ingestion.position_observation (batch_id) WHERE mandate_basis IS NOT NULL;

ALTER TABLE knowledge.identity_candidate ADD COLUMN IF NOT EXISTS competition_scope text;
CREATE INDEX mandate_identity_scope_idx ON knowledge.identity_candidate (competition_scope)
    WHERE method = 'dated_mandate' AND rule_version = 1 AND state <> 'superseded';

DO $$
BEGIN
    IF to_regclass('knowledge.identity_resolution_rule') IS NOT NULL THEN
        INSERT INTO knowledge.identity_resolution_rule
            (method, rule_version, claimant_competition, require_distinct_documents)
        VALUES ('dated_mandate', 1, 'matching_scope', true);
    END IF;
END;
$$;

CREATE VIEW knowledge.mandate_input AS
SELECT p.observation_id, p.mandate_basis AS basis, p.mandate_role AS role, p.mandate_authorities AS authorities,
       p.position_kind, p.effective_from, p.effective_to, p.temporal_status, proof.observed_on,
       position.person_id, position.organization_id, position.source,
       document.producer, document.sha256, document.url, entry.block_value,
       lower(translate(normalize(btrim(holder.given_name || ' ' || holder.family_name)), '’‐‑', '''--')) AS holder,
       holder.normalized_name_parts AS name_parts
FROM ingestion.position_observation AS p
JOIN read_model.projected_position AS position USING (observation_id)
JOIN ingestion.person_observation AS holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
JOIN ingestion.observation AS proof ON proof.id = p.observation_id
JOIN ingestion.document AS document ON document.id = position.document_id
JOIN knowledge.reconciliation_candidate_evidence AS entry ON entry.observation_id = p.observation_id
    AND (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'episode', 'holder-day')
WHERE p.mandate_basis IS NOT NULL AND btrim(holder.family_name) <> '' AND btrim(proof.locator) <> ''
  AND proof.observed_on IS NOT NULL AND btrim(document.producer) <> '' AND btrim(document.url) <> ''
  AND CASE p.mandate_basis
      WHEN 'Appointment' THEN proof.assertion_kind = 'official_decision' AND p.effective_to IS NULL AND p.temporal_status = 'unknown'
      ELSE proof.assertion_kind = 'official_record' AND p.effective_from <= proof.observed_on
           AND (p.effective_to IS NULL OR p.effective_to <= proof.observed_on)
           AND btrim(holder.given_name) <> '' AND holder.normalized_name_parts IS NOT NULL
           AND NOT '' = ANY(holder.normalized_name_parts)
           AND (p.temporal_status = 'ended') = (p.effective_to IS NOT NULL)
  END;


-- The start day is mandatory on both sides, even when the documents also
-- cite an act. Only this block can contain a compatible appointment.
CREATE FUNCTION knowledge.reconcile_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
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
        -- Ignore singletons before checking any public proof. Each peer still
        -- has to pass the bounded, current-evidence selection below.
        SELECT a.* FROM knowledge.mandate_input AS a
        WHERE a.block_value = ANY(touched) AND a.basis IN ('Appointment', 'Register')
          AND EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence AS peer
              WHERE (peer.visibility_scope, peer.target_kind, peer.block_kind, peer.block_value) =
                    ('public', 'episode', 'holder-day', a.block_value)
                AND peer.observation_id <> a.observation_id)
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

-- A catalogue withdrawal may hide an admitted batch of a different source.
-- Use the binding that was actually revoked, including its private aliases.
CREATE FUNCTION knowledge.recheck_withdrawn_mandate() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.reconcile_mandates(ARRAY[NEW.admitted_batch_id]);
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_withdrawn_mandate
    AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL AND NEW.admitted_batch_id IS NOT NULL)
    EXECUTE FUNCTION knowledge.recheck_withdrawn_mandate();

-- An appointment proves a start, not an end. Two registers must agree
-- on both bounds. A disputed end does not undo the identity decision.
CREATE VIEW read_model.mandate_identity AS
SELECT link.claim_observation_id, link.decision_observation_id, link.claimant_id, link.subject_id,
       a.basis = 'Appointment' OR a.effective_to IS NOT DISTINCT FROM b.effective_to AS same_episode
FROM knowledge.identity_candidate AS link
JOIN knowledge.mandate_input AS a ON (a.observation_id, a.person_id) = (link.claim_observation_id, link.claimant_id)
JOIN knowledge.mandate_input AS b ON (b.observation_id, b.person_id) = (link.decision_observation_id, link.subject_id)
WHERE link.method = 'dated_mandate' AND link.rule_version = 1 AND link.state = 'confirmed'
  AND knowledge.candidate_is_current('episode', link.claim_observation_id, NULL)
  AND knowledge.candidate_is_current('episode', link.decision_observation_id, NULL);
