-- Archived organizational evidence has its own observation. It is not a
-- present-day identity or a relationship in the current directory.
DO $$
DECLARE
    allowed text;
BEGIN
    SELECT pg_get_expr(conbin, conrelid) INTO STRICT allowed
    FROM pg_constraint WHERE conrelid = 'ingestion.observation'::regclass
      AND conname = 'observation_kind_check';
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check;
    EXECUTE format('ALTER TABLE ingestion.observation ADD CONSTRAINT observation_kind_check CHECK ((%s) OR kind = %L)',
                   allowed, 'institutional_attachment');
END;
$$;

CREATE TABLE ingestion.institutional_attachment (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation(id) ON DELETE CASCADE,
    office_key text NOT NULL CHECK (btrim(office_key) <> ''),
    alternate_key text CHECK (btrim(alternate_key) <> '' AND alternate_key <> office_key),
    office_name text NOT NULL CHECK (btrim(office_name) <> ''),
    parent_key text NOT NULL CHECK (btrim(parent_key) <> '' AND parent_key <> office_key),
    institution text NOT NULL CHECK (btrim(institution) <> ''),
    updated_on date
);

CREATE INDEX attachment_office ON ingestion.institutional_attachment(office_key);
CREATE INDEX attachment_alternate ON ingestion.institutional_attachment(alternate_key) WHERE alternate_key IS NOT NULL;

CREATE VIEW read_model.institutional_attachment AS
SELECT a.*, b.source, o.observed_on
FROM ingestion.institutional_attachment a
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = a.observation_id LIMIT 1
) o
JOIN ingestion.batch b ON b.id = o.batch_id
JOIN ingestion.document d ON d.id = b.document_id
JOIN ingestion.source_scope accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (b.source, b.publication_scope, b.revision)
WHERE EXISTS (
    SELECT FROM knowledge.published_revision p
    WHERE (p.source, p.scope, p.revision) = (accepted.source, accepted.scope, accepted.revision) AND p.visible
) AND b.publication_mode = 'overlapping' AND o.kind = 'institutional_attachment'
  AND o.assertion_kind = 'official_record' AND o.observed_on = d.published_on
  AND btrim(o.locator) <> '' AND (a.updated_on IS NULL OR a.updated_on <= o.observed_on);

-- A renamed service or reassigned identifier can invalidate another office's
-- proof. Keep withdrawn rows here to find dependants even after revocation.
CREATE VIEW knowledge.attachment_claim AS
SELECT a.observation_id, o.batch_id, p.observation_id AS claim
FROM ingestion.institutional_attachment a
JOIN ingestion.observation o ON o.id = a.observation_id
JOIN ingestion.batch b ON b.id = o.batch_id
CROSS JOIN LATERAL (
    SELECT a.office_key
    UNION ALL
    SELECT bridge.office_key
    FROM ingestion.institutional_attachment bridge
    JOIN ingestion.observation link ON link.id = bridge.observation_id
    JOIN ingestion.batch origin ON origin.id = link.batch_id AND origin.source = b.source
    WHERE bridge.alternate_key IN (a.office_key, a.alternate_key) AND bridge.office_key <> a.office_key
) affected
JOIN read_model.projected_identity org ON (org.source, org.source_entity_id) = (b.source, affected.office_key)
JOIN read_model.projected_position p ON p.organization_id = org.entity_id;

CREATE FUNCTION knowledge.assignment_context(claim bigint, institution text, effective date)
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

    -- The register may have changed identifiers. Require a unique published
    -- correspondence, then the same dated record on both sides of the act.
    RETURN QUERY
    WITH evidence AS NOT MATERIALIZED (
        SELECT a.* FROM read_model.institutional_attachment a WHERE a.source = unit.source
    ), bridge AS (
        SELECT min(a.observation_id) FILTER (WHERE a.office_name = unit.name) AS id,
               min(a.alternate_key) AS old_key
        FROM evidence a
        WHERE a.office_key = unit.key AND a.alternate_key IS NOT NULL
        HAVING count(DISTINCT a.alternate_key) = 1 AND bool_or(a.office_name = unit.name)
    ), history AS (
        SELECT a.*, bridge.id AS mapping
        FROM bridge JOIN evidence a ON a.office_key = bridge.old_key
        WHERE NOT EXISTS (SELECT FROM evidence other
            WHERE other.alternate_key = bridge.old_key AND other.office_key <> unit.key)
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

    WITH mentions AS MATERIALIZED (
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
               EXISTS (SELECT FROM knowledge.assignment_context(h.observation_id, statement.institution, a.effective_on)) AS agrees,
               NOT EXISTS (
                   SELECT FROM deferred other WHERE other.office = h.office
                     AND statement.refs && other.citations
               ) AS uncontested
        FROM hits h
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
                AND (cessation.institution IS NULL OR EXISTS (
                    SELECT FROM knowledge.assignment_context(h.observation_id, cessation.institution, ending.effective_on)))
                AND ending.published_on <= h.observed_on AND (
                    (ending.effective_on BETWEEN a.effective_on AND h.observed_on AND
                     (h.effective_to IS NULL OR ending.effective_on < h.effective_to)) OR
                    (ending.effective_on IS NULL AND cessation.refs && h.citations))
          )
    ), pairs AS MATERIALIZED (
        SELECT claim, decision, claimant, subject, reference,
               CASE WHEN agrees AND uncontested
                          AND count(*) FILTER (WHERE agrees) OVER (PARTITION BY claim) = 1
                          AND count(*) FILTER (WHERE agrees) OVER (PARTITION BY representative) = 1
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

CREATE OR REPLACE FUNCTION knowledge.recheck_assignment_withdrawal() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    offices text[];
BEGIN
    IF NOT EXISTS (SELECT FROM changes) OR NOT EXISTS (
        SELECT FROM knowledge.reconciliation_candidate_evidence item
        JOIN ingestion.observation proof ON proof.id = item.observation_id
        JOIN ingestion.batch b ON b.id = proof.batch_id
        WHERE item.block_kind = 'cited-assignment' AND b.source IN (SELECT source FROM changes)
    ) THEN
        RETURN NULL;
    END IF;
    WITH documents AS MATERIALIZED (
        SELECT d.id FROM changes c
        JOIN ingestion.withdrawn_document d ON d.source = c.source AND d.withdrawal_key = c.external_id
        WHERE c.scope = 'document'
    ), affected AS MATERIALIZED (
        SELECT o.id
        FROM changes c
        JOIN ingestion.batch b ON b.source = c.source
        JOIN ingestion.observation o ON o.batch_id = b.id
        WHERE c.scope = 'observation' AND c.external_id IN (o.external_id, o.source_record_id)
        UNION
        SELECT o.id FROM documents d
        JOIN ingestion.batch b ON b.document_id = d.id
        JOIN ingestion.observation o ON o.batch_id = b.id
        UNION
        SELECT linked.observation_id FROM documents d
        JOIN ingestion.observation_document linked ON linked.document_id = d.id
        UNION
        SELECT k.observation_id FROM changes c
        JOIN ingestion.observation_withdrawal_key k USING (scope, external_id)
        JOIN ingestion.observation o ON o.id = k.observation_id
        JOIN ingestion.batch b ON b.id = o.batch_id AND b.source = c.source
    ), supports AS (
        SELECT id FROM affected
        UNION
        SELECT p.claim FROM affected a JOIN knowledge.attachment_claim p ON p.observation_id = a.id
        UNION
        SELECT p.observation_id
        FROM affected a
        JOIN knowledge.identity_evidence e ON e.observation_id = a.id
        JOIN read_model.projected_position p ON e.entity_id IN (p.person_id, p.organization_id)
        UNION
        SELECT p.observation_id
        FROM affected a
        JOIN ingestion.organization_observation lost ON lost.observation_id = a.id
        JOIN ingestion.organization_observation other ON other.batch_id = lost.batch_id
          AND coalesce(other.institution_key, other.normalized_name) = coalesce(lost.institution_key, lost.normalized_name)
          AND other.observation_id <> lost.observation_id
        JOIN ingestion.position_observation p ON (p.batch_id, p.organization_key) = (other.batch_id, other.source_entity_id)
        UNION
        SELECT p.observation_id
        FROM read_model.projected_relationship r
        JOIN read_model.projected_position p ON p.organization_id = r.subject_id
        WHERE r.observation_id IN (SELECT id FROM affected) OR r.object_id IN (
            SELECT e.entity_id FROM affected a JOIN knowledge.identity_evidence e ON e.observation_id = a.id)
    )
    SELECT array_agg(DISTINCT item.block_value::jsonb ->> 0)
    INTO offices
    FROM supports s
    CROSS JOIN LATERAL (
        -- A newly indexed block may still be absent from the planner statistics.
        SELECT block_value, block_kind, visibility_scope
        FROM knowledge.reconciliation_candidate_evidence WHERE observation_id = s.id OFFSET 0
    ) item
    WHERE item.block_kind = 'cited-assignment' AND item.visibility_scope = 'public';

    PERFORM knowledge.reconcile_assignments(offices);
    RETURN NULL;
END;
$$;

CREATE OR REPLACE VIEW read_model.supported_assignment AS
SELECT c.claimant_id AS canonical_id, c.subject_id AS alias_id,
       c.claim_observation_id, c.decision_observation_id, c.reference_id, c.rule_version
FROM knowledge.identity_candidate c
JOIN ingestion.assignment_proof proof ON proof.observation_id = c.decision_observation_id
JOIN ingestion.nominal_decision_observation act ON act.observation_id = c.decision_observation_id
CROSS JOIN LATERAL knowledge.assignment_context(c.claim_observation_id, proof.institution, act.effective_on) context
WHERE (c.method, c.rule_version, c.state) = ('nominal_document', 3, 'confirmed')
  AND c.reference_id <> ''
  AND knowledge.candidate_is_current('episode', c.claim_observation_id, NULL)
  AND EXISTS (
      SELECT FROM read_model.nominal_decision d
      WHERE d.observation_id = c.decision_observation_id AND d.subject_id = c.subject_id
      OFFSET 0
  );

CREATE OR REPLACE FUNCTION read_model.cited_assignment_pieces(canonical uuid, alias uuid)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT DISTINCT piece.*
    FROM read_model.cited_assignment c
    JOIN ingestion.observation claim ON claim.id = c.claim_observation_id
    JOIN ingestion.observation proof ON proof.id = c.decision_observation_id
    JOIN ingestion.nominal_decision_observation d ON d.observation_id = proof.id
    LEFT JOIN ingestion.assignment_proof mapped ON mapped.observation_id = proof.id
    LEFT JOIN LATERAL knowledge.assignment_context(claim.id, mapped.institution, d.effective_on) context ON mapped.institution IS NOT NULL
    LEFT JOIN ingestion.observation relation ON relation.id = context.relation_id
    LEFT JOIN ingestion.observation parent ON parent.id = context.parent_id
    LEFT JOIN ingestion.observation bridge ON bridge.id = context.bridge_id
    CROSS JOIN LATERAL (VALUES
        (1, 'assignment', claim.id, claim.locator, NULL::text, NULL::text),
        (2, 'appointment', proof.id, proof.locator, d.context_locator, mapped.record_url),
        (3, 'attachment', relation.id, relation.locator, NULL, NULL),
        (4, CASE WHEN bridge.id IS NULL THEN 'institution' ELSE 'attachment' END, parent.id, parent.locator, NULL, NULL),
        (5, 'identifier', bridge.id, bridge.locator, NULL, NULL)
    ) piece
    WHERE piece.column3 IS NOT NULL AND (c.canonical_id, c.alias_id) = (canonical, alias);
$$;
