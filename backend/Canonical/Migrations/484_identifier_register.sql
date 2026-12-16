-- Each new row documents a parent or an identifier, with its own locator
-- and withdrawal keys. Preserve the older composite observations for audit.
ALTER TABLE ingestion.institutional_attachment
    ALTER COLUMN parent_key DROP NOT NULL,
    ALTER COLUMN institution DROP NOT NULL,
    ADD CONSTRAINT institutional_evidence_shape CHECK (
        (parent_key IS NOT NULL AND institution IS NOT NULL AND alternate_key IS NULL)
        OR (parent_key IS NULL AND institution IS NULL AND alternate_key IS NOT NULL AND updated_on IS NULL)
    ) NOT VALID;

-- Only the historical JSON reader lost mappings. A supplementary receipt
-- must describe the same bytes and cannot replace the original edition.
CREATE VIEW ingestion.incomplete_identifier_register AS
SELECT b.id AS batch_id, b.source, d.external_id, d.sha256,
       b.publication_scope || ':identifiers' AS correction_scope,
       NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = b.document_id)
       AND NOT EXISTS (
           SELECT FROM knowledge.scope_projection p
           WHERE (p.source, p.scope) = (b.source, b.publication_scope || ':identifiers')
       ) AS pending
FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
WHERE b.source = 'dila' AND b.publication_mode = 'overlapping'
  AND starts_with(b.publication_scope, 'attachments:') AND d.version LIKE 'rules:2:%.json';

CREATE OR REPLACE FUNCTION knowledge.assignment_context(claim bigint, institution text, effective date)
RETURNS TABLE(relation_id bigint, parent_id bigint, bridge_id bigint)
LANGUAGE plpgsql STABLE ROWS 1 SET jit = off AS $$
DECLARE
    unit record;
BEGIN
    RETURN QUERY SELECT current.relation_id, current.parent_id, NULL::bigint
        FROM knowledge.assignment_context(claim, institution) current;
    IF FOUND OR institution IS NULL OR effective IS NULL THEN
        RETURN;
    END IF;

    SELECT org.source, org.source_entity_id AS key, coalesce(u.institution_key, u.normalized_name) AS name
    INTO unit FROM read_model.projected_position p
    JOIN read_model.projected_identity org ON org.entity_id = p.organization_id
    JOIN ingestion.organization_observation u ON u.observation_id = org.observation_id
    WHERE p.observation_id = claim;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    RETURN QUERY
        SELECT min(a.observation_id), NULL::bigint, NULL::bigint
        FROM read_model.institutional_attachment a
        WHERE (a.source, a.office_key, a.office_name) = (unit.source, unit.key, unit.name)
          AND a.observed_on = effective AND a.institution = $2
        HAVING count(DISTINCT a.parent_key) = 1;
    IF FOUND THEN
        RETURN;
    END IF;

    -- The old reader discarded collisions. Until every affected edition has
    -- been reread or revoked, it cannot establish a unique correspondence.
    IF EXISTS (SELECT FROM ingestion.incomplete_identifier_register r WHERE r.source = unit.source AND r.pending) THEN
        RETURN;
    END IF;

    -- The register may have changed identifiers. Require a unique published
    -- correspondence, then the same dated record on both sides of the act.
    RETURN QUERY
    WITH evidence AS NOT MATERIALIZED (
        SELECT a.* FROM read_model.institutional_attachment a WHERE a.source = unit.source
    ), bridge AS (
        SELECT min(a.observation_id) FILTER (WHERE a.office_name = unit.name) AS id,
               min(a.alternate_key) AS old_key
        FROM evidence a
        WHERE a.office_key = unit.key AND a.parent_key IS NULL
        HAVING count(DISTINCT a.alternate_key) = 1 AND bool_or(a.office_name = unit.name)
    ), history AS (
        SELECT a.*, bridge.id AS mapping
        FROM bridge JOIN evidence a ON a.office_key = bridge.old_key
        WHERE a.parent_key IS NOT NULL AND NOT EXISTS (SELECT FROM evidence other
            WHERE other.alternate_key = bridge.old_key AND other.parent_key IS NULL AND other.office_key <> unit.key)
    ), bounds AS (
        SELECT max(observed_on) FILTER (WHERE observed_on <= effective) AS earlier,
               min(observed_on) FILTER (WHERE observed_on >= effective) AS later
        FROM history
    )
    SELECT min(h.observation_id) FILTER (WHERE h.observed_on = b.earlier),
           min(h.observation_id) FILTER (WHERE h.observed_on = b.later AND b.later <> b.earlier),
           min(h.mapping)
    FROM bounds b JOIN history h ON h.observed_on IN (b.earlier, b.later)
    WHERE b.earlier IS NOT NULL AND b.later IS NOT NULL
    HAVING bool_and(h.office_name = unit.name AND h.institution = $2
                    AND h.updated_on IS NOT NULL AND h.updated_on <= effective)
       AND count(DISTINCT (h.parent_key, h.updated_on)) = 1;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.reconcile_assignments(offices text[], replaced bigint[] DEFAULT '{}') RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF coalesce(cardinality(offices), 0) = 0 THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);

    -- Losing an unverified bridge must not promote a rival or dismiss a
    -- possible cessation during an upgrade.
    WITH pending AS MATERIALIZED (
        SELECT DISTINCT source FROM ingestion.incomplete_identifier_register WHERE pending
    ), mentions AS MATERIALIZED (
        SELECT c.observation_id, p.person_id, p.source, proof.observed_on, detail.effective_from, detail.effective_to,
               array_agg(ROW(c.block_kind, c.block_value)::knowledge.reconciliation_block_key) AS blocks,
               array_agg(c.block_value::jsonb ->> 1) AS citations, c.representative AS office
        FROM knowledge.reconciliation_candidate_evidence c
        JOIN read_model.projected_position p USING (observation_id)
        JOIN ingestion.observation proof ON proof.id = c.observation_id
        JOIN ingestion.position_observation detail USING (observation_id)
        WHERE (c.visibility_scope, c.target_kind, c.block_kind) = ('public', 'assignment', 'cited-assignment')
          AND c.representative = ANY(offices) AND NOT detail.temporal_conflict
        GROUP BY c.observation_id, c.representative, p.person_id, p.source, proof.observed_on, detail.effective_from, detail.effective_to
    ), hits AS MATERIALIZED (
        SELECT m.*, hit.observation_id AS appointment, hit.representative,
               count(*) OVER (PARTITION BY m.observation_id) AS targets
        FROM mentions m
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', 'appointment',
            m.blocks, NULL, 21, m.source, m.person_id, m.observed_on) hit
    ), deferred AS MATERIALIZED (
        -- The unevaluated tail can include a rival's sole candidate.
        SELECT DISTINCT office, citations FROM hits
        WHERE targets > 20 AND knowledge.candidate_is_current('episode', observation_id, NULL)
    ), eligible AS MATERIALIZED (
        SELECT h.observation_id AS claim, h.appointment AS decision, h.person_id AS claimant, d.subject_id AS subject,
               h.representative, citation.id AS reference,
               waiting.source IS NOT NULL AND statement.institution IS NOT NULL AS uncertain,
               EXISTS (SELECT FROM knowledge.assignment_context(h.observation_id, statement.institution, a.effective_on)) AS agrees,
               NOT EXISTS (
                   SELECT FROM deferred other WHERE other.office = h.office
                     AND statement.refs && other.citations
               ) AS uncontested
        FROM hits h
        LEFT JOIN pending waiting ON waiting.source = h.source
        JOIN read_model.projected_nominal_decision d ON d.observation_id = h.appointment
        JOIN ingestion.nominal_decision_observation a ON a.observation_id = h.appointment
        JOIN ingestion.assignment_proof statement ON statement.observation_id = h.appointment
        CROSS JOIN LATERAL (
            SELECT id FROM unnest(statement.refs) WITH ORDINALITY AS cited(id, priority)
            WHERE id = ANY(h.citations) ORDER BY priority LIMIT 1
        ) citation
        WHERE h.targets <= 20 AND knowledge.candidate_is_current('episode', h.observation_id, NULL)
          AND a.effective_on <= h.observed_on AND (h.effective_to IS NULL OR h.effective_to >= a.effective_on)
          AND (h.effective_from IS NULL OR h.effective_from = a.effective_on)
          AND NOT EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence stop
              JOIN ingestion.assignment_proof cessation USING (observation_id)
              CROSS JOIN LATERAL (
                  SELECT * FROM read_model.nominal_decision
                  WHERE observation_id = stop.observation_id LIMIT 1
              ) ending
              WHERE (stop.visibility_scope, stop.target_kind, stop.block_kind, stop.block_value) =
                    ('public', 'assignment-end', 'cited-assignment', jsonb_build_array(h.office, '')::text)
                AND (cessation.institution IS NULL OR waiting.source IS NOT NULL OR EXISTS (
                    SELECT FROM knowledge.assignment_context(h.observation_id, cessation.institution, ending.effective_on)))
                AND ending.published_on <= h.observed_on AND (
                    (ending.effective_on BETWEEN a.effective_on AND h.observed_on AND
                     (h.effective_to IS NULL OR ending.effective_on < h.effective_to)) OR
                    (ending.effective_on IS NULL AND cessation.refs && h.citations))
          )
    ), pairs AS MATERIALIZED (
        SELECT claim, decision, claimant, subject, reference,
               CASE WHEN agrees AND uncontested
                          AND count(*) FILTER (WHERE agrees OR uncertain) OVER (PARTITION BY claim) = 1
                          AND count(*) FILTER (WHERE agrees OR uncertain) OVER (PARTITION BY representative) = 1
                    THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM eligible
    ), retired AS (
        UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
        WHERE old.method = 'nominal_document' AND old.rule_version = 3 AND old.state <> 'superseded'
          AND (old.claim_observation_id = ANY(replaced) OR old.claim_observation_id IN (SELECT observation_id FROM mentions))
          AND NOT EXISTS (SELECT FROM pairs WHERE (claim, decision) =
              (old.claim_observation_id, old.decision_observation_id))
    )
    INSERT INTO knowledge.identity_candidate AS link (claim_observation_id, decision_observation_id,
        claimant_id, subject_id, reference_id, rule_version, method, state)
    SELECT claim, decision, claimant, subject, reference, 3, 'nominal_document', state FROM pairs
    ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
    DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
    WHERE (link.state, link.reference_id) IS DISTINCT FROM (EXCLUDED.state, EXCLUDED.reference_id);
END;
$$;

-- The last correction or withdrawal may make a different edition usable.
-- One observation represents a whole receipt for these two transitions.
CREATE OR REPLACE VIEW knowledge.attachment_claim AS
WITH offices AS NOT MATERIALIZED (
    SELECT a.observation_id, o.batch_id, b.source, a.office_key,
           CASE WHEN a.parent_key IS NULL THEN a.alternate_key ELSE a.office_key END AS historical_key
    FROM ingestion.institutional_attachment a
    JOIN ingestion.observation o ON o.id = a.observation_id
    JOIN ingestion.batch b ON b.id = o.batch_id
), affected AS (
    SELECT observation_id, batch_id, source, office_key FROM offices
    UNION ALL
    SELECT a.observation_id, a.batch_id, a.source, bridge.office_key
    FROM offices a
    JOIN ingestion.institutional_attachment bridge ON bridge.alternate_key = a.historical_key
        AND bridge.parent_key IS NULL AND bridge.office_key <> a.office_key
    JOIN ingestion.observation link ON link.id = bridge.observation_id
    JOIN ingestion.batch origin ON origin.id = link.batch_id AND origin.source = a.source
)
SELECT a.observation_id, a.batch_id, p.observation_id AS claim
FROM affected a
JOIN knowledge.identity org ON (org.source, org.kind, org.source_entity_id) = (a.source, 'organization', a.office_key)
JOIN read_model.projected_position p ON p.organization_id = org.id
UNION ALL
SELECT first_row.id, batch.id, p.observation_id
FROM ingestion.incomplete_identifier_register r
JOIN ingestion.batch batch ON batch.source = r.source
    AND (batch.id = r.batch_id OR batch.publication_scope = r.correction_scope)
LEFT JOIN LATERAL (
    SELECT id FROM ingestion.observation WHERE batch_id = batch.id ORDER BY external_id LIMIT 1
) first_row ON true
JOIN read_model.projected_position p ON p.source = r.source
JOIN ingestion.assignment_proof proof ON proof.observation_id = p.observation_id;

SELECT knowledge.reconcile_assignments(array_agg(DISTINCT proof.office))
FROM ingestion.incomplete_identifier_register r
JOIN read_model.projected_position p ON p.source = r.source
JOIN ingestion.assignment_proof proof ON proof.observation_id = p.observation_id
HAVING count(*) > 0;
