-- The SQL migration only records schema. A change to a reader advances its
-- own revision and resumes from stored observations in a separate transaction.
CREATE TABLE operations.official_appointment_mapping (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    revision integer NOT NULL CHECK (revision >= 0)
);
INSERT INTO operations.official_appointment_mapping(revision) VALUES (0);

CREATE TABLE ingestion.assignment_proof (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation(id) ON DELETE CASCADE,
    version integer NOT NULL CHECK (version > 0),
    office text NOT NULL CHECK (btrim(office) <> ''),
    refs text[] NOT NULL CHECK (cardinality(refs) > 0 AND NOT ('' = ANY(refs)) AND array_position(refs, NULL) IS NULL),
    institution text CHECK (btrim(institution) <> ''),
    record_url text
);

CREATE FUNCTION ingestion.save_assignment_proofs(batch uuid, proofs json)
RETURNS void LANGUAGE sql AS $$
    INSERT INTO ingestion.assignment_proof AS old
    SELECT o.id, p."Version", p."Office", p."References", p."Institution", p."RecordUrl"
    FROM json_to_recordset(proofs) p("ExternalId" text, "Version" integer, "Office" text, "References" text[],
                                    "Institution" text, "RecordUrl" text)
    JOIN ingestion.observation o ON o.batch_id = batch AND o.external_id = p."ExternalId"
    WHERE o.kind IN ('position', 'nominal_decision') AND o.visibility = 'public' AND btrim(o.locator) <> ''
    ON CONFLICT (observation_id) DO UPDATE SET version = EXCLUDED.version, office = EXCLUDED.office,
        refs = EXCLUDED.refs, institution = EXCLUDED.institution, record_url = EXCLUDED.record_url
    WHERE old.version < EXCLUDED.version;
$$;

-- This optional comparison key never replaces the label used for search.
ALTER TABLE ingestion.organization_observation ADD COLUMN institution_key text;
CREATE INDEX organization_institution_key ON ingestion.organization_observation
    USING hash ((coalesce(institution_key, normalized_name)));

-- An unqualified appointment needs an unambiguous office. An explicit
-- institutional qualifier needs its own public organizational attachment.
CREATE FUNCTION knowledge.assignment_context(claim bigint, institution text)
RETURNS TABLE(relation_id bigint, parent_id bigint)
LANGUAGE plpgsql STABLE ROWS 1 SET jit = off AS $$
DECLARE
    unit record;
BEGIN
    SELECT o.entity_id, o.source, o.revision, u.batch_id, u.observation_id,
           coalesce(u.institution_key, u.normalized_name) AS name
    INTO unit FROM read_model.projected_position p
    JOIN read_model.projected_identity o ON o.entity_id = p.organization_id
    JOIN ingestion.organization_observation u ON u.observation_id = o.observation_id
    WHERE p.observation_id = claim;
    IF NOT FOUND THEN
        RETURN;
    END IF;
    IF institution IS NULL THEN
        RETURN QUERY SELECT NULL::bigint, NULL::bigint WHERE NOT EXISTS (
            SELECT FROM ingestion.organization_observation other
            WHERE other.batch_id = unit.batch_id AND other.observation_id <> unit.observation_id
              AND coalesce(other.institution_key, other.normalized_name) = unit.name
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = other.observation_id OFFSET 0)
        );
    ELSE
        RETURN QUERY
        SELECT min(r.observation_id), min(parent.observation_id)
        FROM read_model.projected_relationship r
        JOIN ingestion.relationship_observation link USING (observation_id)
        JOIN read_model.projected_identity parent ON parent.entity_id = r.object_id
        JOIN ingestion.organization_observation title ON title.observation_id = parent.observation_id
        WHERE r.subject_id = unit.entity_id AND (r.source, r.revision) = (unit.source, unit.revision)
          AND link.relationship_type = 'PART_OF' AND coalesce(title.institution_key, title.normalized_name) = institution
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = r.observation_id OFFSET 0)
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = parent.observation_id OFFSET 0)
        HAVING count(*) = 1;
    END IF;
END;
$$;

-- The adapter has independently normalized the holder, office and citation.
-- A second reading of one statement keeps the same target in the shared index.
CREATE FUNCTION knowledge.reconcile_assignments(offices text[], replaced bigint[] DEFAULT '{}') RETURNS void LANGUAGE plpgsql SET jit = off AS $$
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
               EXISTS (SELECT FROM knowledge.assignment_context(h.observation_id, statement.institution)) AS agrees,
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
                    SELECT FROM knowledge.assignment_context(h.observation_id, cessation.institution)))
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

CREATE FUNCTION knowledge.index_assignments(batch uuid, previous uuid)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    retired text[];
    replaced bigint[];
    arriving text[];
BEGIN
    IF batch IS NOT NULL AND NOT EXISTS (
        SELECT FROM ingestion.observation o JOIN ingestion.assignment_proof proof ON proof.observation_id = o.id
        WHERE o.batch_id IN (batch, previous)
    ) THEN
        RETURN;
    END IF;
    WITH prior AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence old
        USING ingestion.observation proof
        WHERE old.block_kind = 'cited-assignment' AND old.visibility_scope = 'public'
          AND old.observation_id = proof.id AND (batch IS NULL OR proof.batch_id = previous)
        RETURNING old.block_value, old.target_kind, old.observation_id
    )
    SELECT array_agg(DISTINCT block_value::jsonb ->> 0),
           array_agg(DISTINCT observation_id) FILTER (WHERE target_kind = 'assignment')
    INTO retired, replaced FROM prior;

    WITH inputs AS MATERIALIZED (
        SELECT o.id, o.external_id, edition.source, mapped.office, mapped.refs,
               CASE WHEN p.observation_id IS NOT NULL THEN 'assignment'
                    WHEN act.decision_kind = 'nomination' THEN 'appointment' ELSE 'assignment-end' END AS target
        FROM ingestion.assignment_proof mapped
        JOIN ingestion.observation o ON o.id = mapped.observation_id
        JOIN ingestion.batch edition ON edition.id = o.batch_id
        LEFT JOIN ingestion.position_observation p ON p.observation_id = o.id
        LEFT JOIN ingestion.nominal_decision_observation act ON act.observation_id = o.id
        WHERE (batch IS NULL OR o.batch_id = batch) AND (
            (p.position_kind = 'administrative_assignment' AND p.temporal_status = 'observed_current'
             AND o.assertion_kind = 'official_record' AND o.observed_on IS NOT NULL
             AND EXISTS (SELECT FROM read_model.projected_position WHERE observation_id = o.id))
            OR (act.decision_kind IN ('nomination', 'fin_fonctions') AND o.assertion_kind = 'official_decision'
                AND btrim(act.excerpt) <> ''
                AND EXISTS (SELECT FROM read_model.projected_nominal_decision WHERE observation_id = o.id))
        )
    ), additions AS (
        INSERT INTO knowledge.reconciliation_candidate_evidence
        SELECT 'public', item.target, 'cited-assignment', jsonb_build_array(item.office, ref)::text,
               CASE WHEN item.target = 'assignment' THEN item.office
                    ELSE jsonb_build_array(item.source, item.external_id)::text END, item.id
        FROM inputs item
        CROSS JOIN unnest(CASE WHEN item.target = 'assignment-end' THEN ARRAY[''] ELSE item.refs END) ref
        ON CONFLICT DO NOTHING
        RETURNING block_value
    )
    SELECT array_agg(DISTINCT block_value::jsonb ->> 0) INTO arriving FROM additions;

    -- Only retire an earlier cited proof when both independently normalized
    -- pieces agree again. Uncited proofs and unread pieces retain their status.
    IF batch IS NULL THEN
        UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
        WHERE (old.method, old.rule_version) = ('nominal_document', 2)
          AND old.reference_id <> '' AND old.state <> 'superseded'
          AND EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence claim
              JOIN knowledge.reconciliation_candidate_evidence act USING (visibility_scope, block_kind, block_value)
              WHERE (claim.visibility_scope, claim.block_kind, claim.target_kind, act.target_kind) =
                    ('public', 'cited-assignment', 'assignment', 'appointment')
                AND (claim.observation_id, act.observation_id) = (old.claim_observation_id, old.decision_observation_id)
          );
    END IF;
    PERFORM knowledge.reconcile_assignments(retired || arriving, replaced);
END;
$$;

-- Revisit only the offices supported by the removed observation, participant
-- or document. A public alternative can then take over at the same commit.
CREATE FUNCTION knowledge.recheck_assignment_withdrawal() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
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

CREATE TRIGGER recheck_nominal_citations AFTER INSERT ON ingestion.withdrawal
REFERENCING NEW TABLE AS changes FOR EACH STATEMENT EXECUTE FUNCTION knowledge.recheck_assignment_withdrawal();

-- Even before the next projection, a restricted participant or an unproved
-- version prevents publication. Multiple editions remain separate supports.
CREATE VIEW read_model.supported_assignment AS
SELECT c.claimant_id AS canonical_id, c.subject_id AS alias_id,
       c.claim_observation_id, c.decision_observation_id, c.reference_id, c.rule_version
FROM knowledge.identity_candidate c
JOIN ingestion.assignment_proof proof ON proof.observation_id = c.decision_observation_id
CROSS JOIN LATERAL knowledge.assignment_context(c.claim_observation_id, proof.institution) context
WHERE (c.method, c.rule_version, c.state) = ('nominal_document', 3, 'confirmed')
  AND c.reference_id <> ''
  AND knowledge.candidate_is_current('episode', c.claim_observation_id, NULL)
  AND EXISTS (
      SELECT FROM read_model.nominal_decision d
      WHERE d.observation_id = c.decision_observation_id AND d.subject_id = c.subject_id
      OFFSET 0
  );

CREATE VIEW read_model.cited_assignment AS
SELECT * FROM read_model.supported_assignment;

DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN
        CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
        SELECT subject_id AS alias_id FROM knowledge.identity_candidate
        WHERE state = 'confirmed' AND (
            (rule_version = 1 AND method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment'))
            OR (method, rule_version) = ('nominal_document', 3));

        CREATE OR REPLACE VIEW read_model.search_alias AS
        SELECT claimant_id AS alias_id, subject_id AS canonical_id FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('exact_legal_unit_siren', 1, 'confirmed')
        UNION ALL
        SELECT subject_id, claimant_id FROM knowledge.identity_candidate
        WHERE state = 'confirmed' AND (
            (rule_version = 1 AND method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment'))
            OR (method, rule_version) = ('nominal_document', 3));
    ELSE
        -- Keep the historical anchors and their publication vetoes. A reference
        -- is mandatory here. Independent appointments retain their own proofs.
        INSERT INTO knowledge.identity_resolution_rule
            (method, rule_version, claimant_competition, referenced_evidence_basis,
             unreferenced_evidence_basis, require_distinct_documents)
        SELECT method, 3, claimant_competition, referenced_evidence_basis,
               unreferenced_evidence_basis, require_distinct_documents
        FROM knowledge.identity_resolution_rule WHERE (method, rule_version) = ('nominal_document', 2);

        CREATE VIEW knowledge.cited_assignment_history AS
        SELECT method, rule_version, claim_observation_id, decision_observation_id, subject_id, subject_id AS alias_id
        FROM knowledge.identity_candidate WHERE (method, rule_version) = ('nominal_document', 3);

        UPDATE knowledge.identity_publication_proof_adapter
        SET members_view = 'read_model.supported_assignment'::regclass,
            member_history_view = 'knowledge.cited_assignment_history'::regclass,
            neighbor_view = 'read_model.nominal_identity_publication_proof'::regclass
        WHERE method = 'nominal_document';

        CREATE OR REPLACE VIEW read_model.nominal_identity_publication_proof AS
        SELECT proof.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
               decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
        FROM read_model.nominal_identity_link_evidence proof
        UNION ALL
        SELECT proof.*, 'nominal_document', claim_observation_id, decision_observation_id, NULL
        FROM read_model.supported_assignment proof;

        CREATE OR REPLACE VIEW read_model.cited_assignment AS
        SELECT p.canonical_id, p.alias_id, v.claim_observation_id, v.decision_observation_id,
               v.reference_id, v.rule_version
        FROM knowledge.identity_publication_link p
        CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id) v
        WHERE p.method = 'nominal_document' AND v.method = p.method AND v.reference_id <> ''
          AND read_model.identity_link_allows_publication(p.canonical_id, p.alias_id);
    END IF;
END;
$$;

CREATE VIEW read_model.cited_identity AS
SELECT DISTINCT ON (a.canonical_id, a.alias_id)
       a.canonical_id, a.alias_id, 'nominal_document'::text AS method, a.rule_version, a.reference_id,
       actor.observation_id AS canonical_observation_id, subject.observation_id AS alias_observation_id
FROM read_model.cited_assignment a
JOIN read_model.projected_identity actor ON actor.entity_id = a.canonical_id
JOIN read_model.projected_identity subject ON subject.entity_id = a.alias_id
WHERE EXISTS (SELECT FROM ingestion.public_observation WHERE id = actor.observation_id OFFSET 0)
  AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = subject.observation_id OFFSET 0)
ORDER BY a.canonical_id, a.alias_id, a.rule_version DESC, a.reference_id;

CREATE OR REPLACE VIEW read_model.current_person_link AS
SELECT * FROM read_model.identified_person_link
UNION ALL
SELECT canonical_id, alias_id FROM read_model.career_identity
UNION ALL
SELECT canonical_id, alias_id FROM read_model.cited_identity;

CREATE FUNCTION read_model.cited_assignment_pieces(canonical uuid, alias uuid)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT DISTINCT piece.*
    FROM read_model.cited_assignment c
    JOIN ingestion.observation claim ON claim.id = c.claim_observation_id
    JOIN ingestion.observation proof ON proof.id = c.decision_observation_id
    JOIN ingestion.nominal_decision_observation d ON d.observation_id = proof.id
    LEFT JOIN ingestion.assignment_proof mapped ON mapped.observation_id = proof.id
    LEFT JOIN LATERAL knowledge.assignment_context(claim.id, mapped.institution) context ON mapped.institution IS NOT NULL
    LEFT JOIN ingestion.observation relation ON relation.id = context.relation_id
    LEFT JOIN ingestion.observation parent ON parent.id = context.parent_id
    CROSS JOIN LATERAL (VALUES
        (1, 'assignment', claim.id, claim.locator, NULL::text, NULL::text),
        (2, 'appointment', proof.id, proof.locator, d.context_locator, mapped.record_url),
        (3, 'attachment', relation.id, relation.locator, NULL, NULL),
        (4, 'institution', parent.id, parent.locator, NULL, NULL)
    ) piece
    WHERE piece.column3 IS NOT NULL AND (c.canonical_id, c.alias_id) = (canonical, alias);
$$;
