-- Historical nominal acts with an attributed role came only from this register.
-- The optional authority is explicit for all subsequent acts, including other registers.
ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN identifier_authority text
    CHECK (btrim(identifier_authority) <> '');
UPDATE ingestion.nominal_decision_observation d SET identifier_authority = 'jorf'
FROM ingestion.batch b
WHERE b.id = d.batch_id AND b.source = 'jorf' AND d.decision_kind = 'nomination'
  AND coalesce(d.extracted_role_title, d.government_role) IS NOT NULL AND d.signed_on IS NOT NULL;

CREATE OR REPLACE FUNCTION knowledge.official_holder_role_key(role text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT btrim(regexp_replace(lower(translate(normalize($1), '’‐‑  ', '''--  ')), '[[:space:]]+', ' ', 'g'));
$$;

-- The two premises are named appointments in the same signed article.
-- Only provisional identity endpoints with their own public evidence can be joined.
CREATE VIEW knowledge.holder_appointment AS
SELECT d.observation_id, p.subject_id, d.identifier_authority, d.text_id, d.article_id,
       d.signed_on, d.published_on, coalesce(d.extracted_role_title, d.government_role) AS title,
       a.normalized_name, a.observation_id AS person_observation_id,
       knowledge.official_holder_role_key(coalesce(d.extracted_role_title, d.government_role)) AS role
FROM ingestion.nominal_decision_observation d
JOIN read_model.projected_nominal_decision p USING (observation_id)
JOIN ingestion.person_observation a ON (a.batch_id, a.source_entity_id) = (d.batch_id, d.person_key)
JOIN knowledge.identity_evidence e ON (e.observation_id, e.entity_id) = (a.observation_id, p.subject_id)
WHERE d.identifier_authority IS NOT NULL AND d.decision_kind = 'nomination' AND d.signed_on IS NOT NULL
  AND coalesce(d.extracted_role_title, d.government_role) IS NOT NULL AND d.article_id <> '' AND d.text_id <> ''
  AND d.signed_on <= d.published_on
  AND (d.government_role IS NULL OR d.extracted_role_title IS NULL OR
       knowledge.official_holder_role_key(d.government_role) = knowledge.official_holder_role_key(d.extracted_role_title));

-- On restored databases, article selections also carry the complete-act
-- dependencies of earlier editions, including the absence of an effective date.
CREATE VIEW ingestion.holder_appointment_restriction AS
SELECT NULL::bigint AS observation_id WHERE false;

DO $$
BEGIN
    IF to_regclass('read_model.government_nominal_decision_proof') IS NOT NULL THEN
        CREATE OR REPLACE VIEW ingestion.holder_appointment_restriction AS
        SELECT d.observation_id
        FROM ingestion.nominal_decision_observation d JOIN ingestion.batch b ON b.id = d.batch_id
        WHERE b.publication_scope = '' AND b.source = 'jorf' AND (
            knowledge.official_holder_stock_change_pending(d.text_id)
            OR ingestion.jorf_article_has_later_daily_update(
                d.text_id, d.article_id, coalesce(b.edition_order, d.published_on::timestamp))
            OR NOT EXISTS (
                SELECT FROM read_model.government_nominal_decision_proof old
                WHERE old.observation_id = d.observation_id OFFSET 0));
    END IF;
END;
$$;

-- An attestation has neither a nominal subject nor a producer to exclude.
-- Apply the visibility test before counting distinct targets in the common index.

CREATE OR REPLACE FUNCTION knowledge.candidate_is_current(target text, proof_id bigint, block text, nominal_source text DEFAULT NULL::text, nominal_subject uuid DEFAULT NULL::uuid, nominal_date date DEFAULT NULL::date)
 RETURNS boolean
 LANGUAGE plpgsql
 STABLE
AS $function$
DECLARE
    edition record;
BEGIN
    IF target = 'appointment' AND block = 'attested-role' THEN
        RETURN EXISTS (
            SELECT FROM knowledge.holder_appointment act
            CROSS JOIN LATERAL (
                SELECT FROM read_model.nominal_decision d WHERE d.observation_id = act.observation_id LIMIT 1
            ) published
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.public_observation
                WHERE id = act.observation_id AND assertion_kind = 'official_decision' LIMIT 1
            ) proof
            WHERE act.observation_id = proof_id AND act.published_on <= nominal_date
              AND read_model.observation_is_published(proof_id)
              AND read_model.observation_is_published(act.person_observation_id)
              AND NOT EXISTS (
                  SELECT FROM ingestion.holder_appointment_restriction r
                  WHERE r.observation_id = proof_id)
        );
    END IF;
    IF target = 'appointment' AND nominal_date IS NOT NULL THEN
        RETURN EXISTS (
            SELECT FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = proof_id AND decision.decision_kind = 'nomination'
              AND decision.source <> nominal_source AND decision.subject_id <> nominal_subject
              AND decision.published_on <= nominal_date AND (block <> 'appointment-day' OR EXISTS (
                  SELECT FROM ingestion.public_observation AS proof WHERE proof.id = proof_id
              ))
        );
    END IF;
    IF target NOT IN ('organization', 'person', 'concept', 'episode') THEN
        RETURN true;
    END IF;
    SELECT batch.source, batch.publication_scope, batch.revision INTO edition
    FROM ingestion.public_observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.id = proof_id;
    IF NOT FOUND THEN
        RETURN false;
    ELSIF edition.publication_scope = '' THEN
        IF NOT EXISTS (SELECT FROM knowledge.source_projection AS projection
                       WHERE (projection.source, projection.revision) = (edition.source, edition.revision)) THEN
            RETURN false;
        END IF;
    ELSIF NOT EXISTS (
        SELECT FROM knowledge.published_revision AS published
        WHERE (published.source, published.scope, published.revision) =
              (edition.source, edition.publication_scope, edition.revision) AND published.visible
    ) THEN
        -- A scoped registry observation must independently satisfy the public
        -- register checks. Never grant visibility to its entire batch.
        RETURN target = 'organization' AND EXISTS (
            SELECT FROM read_model.verified_legal_unit_registration AS unit
            WHERE (unit.siren, unit.observation_id) = (edition.publication_scope, proof_id)
        );
    END IF;
    IF target = 'person' AND EXISTS (
        SELECT FROM ingestion.person_observation WHERE observation_id = proof_id
    ) THEN
        RETURN EXISTS (
            SELECT FROM knowledge.person_notice AS notice
            JOIN read_model.identity AS person USING (observation_id)
            JOIN read_model.identity AS organization ON organization.observation_id = notice.organization_observation_id
            WHERE notice.observation_id = proof_id
        );
    END IF;
    IF target = 'organization' THEN
        RETURN EXISTS (SELECT FROM read_model.identity AS identity WHERE identity.observation_id = proof_id);
    END IF;
    RETURN EXISTS (
        SELECT FROM knowledge.position AS endpoints
        CROSS JOIN LATERAL (
            SELECT FROM read_model.position AS position
            WHERE (position.observation_id, position.person_id, position.organization_id) =
                  (endpoints.observation_id, endpoints.person_id, endpoints.organization_id)
            LIMIT 1
        ) AS active
        WHERE endpoints.observation_id = proof_id
    );
END;
$function$;

-- Evidence from independent editions is cumulative. A cited act, a signing
-- date and a name identify the block. The title alone never identifies a person.
CREATE VIEW knowledge.holder_statement AS
SELECT h.*
FROM ingestion.holder_evidence h
JOIN ingestion.batch b ON b.id = h.batch_id
JOIN knowledge.published_revision s ON s.visible AND (s.source, s.scope, s.revision) =
                                                     (b.source, b.publication_scope, b.revision)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation
    WHERE id = h.observation_id AND assertion_kind = 'official_record' AND observed_on >= h.signed_on LIMIT 1
) proof;

CREATE OR REPLACE FUNCTION knowledge.official_holder_attestation_match(witness_id bigint)
RETURNS TABLE (
    claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
    reference_id text, group_key text, witness_observation_id bigint, canonical_appointment_id bigint,
    alias_appointment_id bigint, canonical_role text, alias_role text, citation_locator text
)
LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    WITH witness AS MATERIALIZED (
        SELECT h.*, replace(knowledge.official_holder_role_key(h.authority_role),
                             ', et auprès ', ' et auprès ') AS role
        FROM knowledge.holder_statement h
        WHERE h.observation_id = $1 AND NOT EXISTS (
            SELECT FROM knowledge.holder_statement other
            WHERE (other.identifier_authority, other.text_id, other.article_id) =
                  (h.identifier_authority, h.text_id, h.article_id)
              AND (other.normalized_name, other.authority_role, other.signed_on) <>
                  (h.normalized_name, h.authority_role, h.signed_on))
    ), citations AS MATERIALIZED (
        SELECT w.identifier_authority, w.normalized_name, c."textId" AS text_id,
               c."signedAt" AS signed_on, min(c.locator) AS locator
        FROM witness w
        CROSS JOIN LATERAL jsonb_to_recordset(w.citations) AS c("textId" text, "signedAt" date, locator text)
        WHERE NOT EXISTS (
            SELECT FROM knowledge.holder_statement other,
                 jsonb_to_recordset(other.citations) AS r("textId" text, "signedAt" date)
            WHERE (other.identifier_authority, other.text_id, other.article_id, r."textId") =
                  (w.identifier_authority, w.text_id, w.article_id, c."textId")
              AND r."signedAt" <> c."signedAt")
        GROUP BY 1, 2, 3, 4
    ), hits AS MATERIALIZED (
        SELECT hit.observation_id, w.role AS authority, w.text_id AS witness_text, count(*) OVER () AS targets
        FROM witness w
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', 'appointment', ARRAY(
            SELECT ROW('attested-role', sha256(convert_to(jsonb_build_array(
                identifier_authority, text_id, signed_on, normalized_name)::text, 'UTF8'))::text)
                ::knowledge.reconciliation_block_key FROM citations
        ), NULL, 21, NULL, NULL, w.signed_on) hit
    ), unique_roles AS MATERIALIZED (
        SELECT a.*, h.authority, h.witness_text, a.observation_id AS appointment_id,
               c.locator AS citation_locator, split_part(a.role, ' auprès ', 1) AS grade,
               count(*) OVER (PARTITION BY a.text_id, a.role) AS competing_appointments
        FROM hits h
        JOIN knowledge.holder_appointment a USING (observation_id)
        JOIN citations c USING (identifier_authority, text_id, signed_on, normalized_name)
        WHERE h.targets <= 20 AND position(' auprès ' IN a.role) > 1
    ), pairs AS (
        SELECT first.subject_id < second.subject_id AS canonical_first, first.subject_id, second.subject_id AS counterpart,
               first.person_observation_id, second.person_observation_id AS counterpart_observation_id,
               first.appointment_id, second.appointment_id AS counterpart_appointment_id,
               first.title, second.title AS counterpart_title, first.text_id, first.witness_text, first.citation_locator,
               count(*) OVER () AS possibilities
        FROM unique_roles AS first
        JOIN unique_roles AS second USING (text_id, article_id, signed_on, grade, citation_locator)
        WHERE first.subject_id <> second.subject_id AND first.role <> second.role
          AND first.competing_appointments = 1 AND second.competing_appointments = 1
          AND first.authority = first.role || ' et ' || substr(second.role, length(second.grade) + 2)
    )
    SELECT least(subject_id, counterpart), greatest(subject_id, counterpart),
           CASE WHEN canonical_first THEN person_observation_id ELSE counterpart_observation_id END,
           CASE WHEN canonical_first THEN counterpart_observation_id ELSE person_observation_id END,
           text_id, witness_text, $1,
           CASE WHEN canonical_first THEN appointment_id ELSE counterpart_appointment_id END,
           CASE WHEN canonical_first THEN counterpart_appointment_id ELSE appointment_id END,
           CASE WHEN canonical_first THEN title ELSE counterpart_title END,
           CASE WHEN canonical_first THEN counterpart_title ELSE title END,
           citation_locator
    FROM pairs
    WHERE possibilities = 1;
$$;

-- Keep the existing provenance of the first confirmation. Endpoints now
-- belong to the producer of each observation, not to the issuing authority.
CREATE OR REPLACE FUNCTION knowledge.validate_official_holder_endpoints() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.claimant_id >= NEW.subject_id OR EXISTS (
        SELECT FROM (VALUES (NEW.claim_observation_id, NEW.claimant_id),
                            (NEW.decision_observation_id, NEW.subject_id)) AS endpoint(observation_id, entity_id)
        WHERE NOT EXISTS (
            SELECT FROM knowledge.identity_evidence AS binding
            JOIN ingestion.person_observation AS person USING (observation_id)
            JOIN knowledge.identity AS identity ON identity.id = binding.entity_id
            JOIN ingestion.batch AS edition ON edition.id = person.batch_id
            WHERE (binding.observation_id, binding.entity_id) = (endpoint.observation_id, endpoint.entity_id)
              AND (identity.source, identity.kind, identity.source_entity_id) =
                  (edition.source, 'person', person.source_entity_id)
        )
    ) THEN
        RAISE EXCEPTION 'Invalid person endpoints for official holder attestation' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE TRIGGER validate_official_holder_endpoints
BEFORE INSERT OR UPDATE OF method, claimant_id, subject_id, claim_observation_id, decision_observation_id
ON knowledge.identity_candidate
FOR EACH ROW WHEN (NEW.method = 'official_holder_attestation')
EXECUTE FUNCTION knowledge.validate_official_holder_endpoints();

ALTER TABLE knowledge.identity_resolution_transition ADD COLUMN IF NOT EXISTS evidence_basis text;

CREATE TABLE IF NOT EXISTS knowledge.official_holder_decision_evidence (
    transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition(id),
    group_key text NOT NULL,
    witness_observation_id bigint NOT NULL REFERENCES ingestion.official_holder_attestation(observation_id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation(observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation(observation_id),
    canonical_appointment_id bigint NOT NULL REFERENCES ingestion.nominal_decision_observation(observation_id),
    alias_appointment_id bigint NOT NULL REFERENCES ingestion.nominal_decision_observation(observation_id),
    canonical_role text NOT NULL, alias_role text NOT NULL, citation_locator text NOT NULL,
    PRIMARY KEY (transition_id, group_key)
);

-- Keep candidate keys even when the proof is not an active representative.
-- A surviving copy or an earlier, independent appointment may be needed on withdrawal.
CREATE INDEX holder_appointments_in_batch ON ingestion.nominal_decision_observation(batch_id)
WHERE identifier_authority IS NOT NULL AND decision_kind = 'nomination' AND coalesce(extracted_role_title, government_role) IS NOT NULL;

CREATE VIEW knowledge.holder_input AS
SELECT h.observation_id, h.batch_id, h.text_id, h.article_id, h.normalized_name,
       ARRAY[h.identifier_authority, h.text_id, h.article_id] AS evidence_key
FROM ingestion.official_holder_attestation h
UNION ALL
SELECT endpoint.id, d.batch_id, d.text_id, d.article_id, a.normalized_name, ARRAY[b.source, d.person_key]
FROM ingestion.nominal_decision_observation d
JOIN ingestion.batch b ON b.id = d.batch_id
JOIN ingestion.person_observation a ON (a.batch_id, a.source_entity_id) = (d.batch_id, d.person_key)
CROSS JOIN LATERAL (VALUES (d.observation_id), (a.observation_id)) endpoint(id)
WHERE d.identifier_authority IS NOT NULL AND d.decision_kind = 'nomination' AND coalesce(d.extracted_role_title, d.government_role) IS NOT NULL;

CREATE FUNCTION knowledge.reconcile_holders(names text[], reason text)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF coalesce(cardinality(names), 0) = 0 THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);

    -- Recheck every competing spelling of an attestation or source person.
    -- The three-part official key and two-part source key cannot coincide.
    -- These dependencies schedule rechecks. They are never identity evidence.
    WITH RECURSIVE inputs AS MATERIALIZED (
        SELECT DISTINCT normalized_name, evidence_key FROM knowledge.holder_input
        WHERE normalized_name IN (SELECT normalized_name FROM ingestion.official_holder_attestation)
    ), affected(name) AS (
        SELECT normalized_name FROM inputs WHERE normalized_name = ANY(names)
        UNION
        SELECT other.normalized_name FROM affected a
        JOIN inputs changed ON changed.normalized_name = a.name
        JOIN inputs other USING (evidence_key)
    )
    SELECT array_agg(name) INTO names FROM affected;
    IF names IS NULL THEN
        RETURN;
    END IF;

    WITH supports AS MATERIALIZED (
        SELECT DISTINCT ON (m.claim_observation_id, m.decision_observation_id, m.group_key) m.*
        FROM ingestion.official_holder_attestation w
        CROSS JOIN LATERAL knowledge.official_holder_attestation_match(w.observation_id) m
        WHERE w.normalized_name = ANY(names)
        ORDER BY m.claim_observation_id, m.decision_observation_id, m.group_key, m.witness_observation_id
    ), proposals AS (
        SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id,
               min(reference_id) AS reference_id,
               sha256(convert_to(jsonb_agg(jsonb_build_array(
                   group_key, witness_observation_id, claim_observation_id, decision_observation_id,
                   canonical_appointment_id, alias_appointment_id, canonical_role, alias_role, citation_locator)
                   ORDER BY group_key COLLATE "C")::text, 'UTF8')) AS fingerprint
        FROM supports GROUP BY 1, 2, 3, 4
    ), pairs AS (
        SELECT p.*, CASE WHEN EXISTS (
            SELECT FROM proposals other
            WHERE (p.claimant_id, p.subject_id) <> (other.claimant_id, other.subject_id)
              AND (p.subject_id IN (other.claimant_id, other.subject_id) OR p.claimant_id IN (other.claimant_id, other.subject_id))
        ) THEN 'ambiguous' ELSE 'confirmed' END AS state
        FROM proposals p
    ), prior AS (
        SELECT c.*, latest.proof_fingerprint
        FROM knowledge.identity_candidate c
        JOIN ingestion.person_observation actor ON actor.observation_id = c.claim_observation_id
        LEFT JOIN LATERAL (
            SELECT t.proof_fingerprint FROM knowledge.identity_resolution_transition t
            WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
                  (c.method, c.rule_version, c.claim_observation_id, c.decision_observation_id)
            ORDER BY t.id DESC LIMIT 1
        ) latest ON true
        WHERE (c.method, c.rule_version) = ('official_holder_attestation', 1)
          AND actor.normalized_name = ANY(names)
    ), changes AS MATERIALIZED (
        SELECT claim_observation_id, decision_observation_id, coalesce(p.claimant_id, c.claimant_id) AS claimant,
               coalesce(p.subject_id, c.subject_id) AS subject, coalesce(p.reference_id, c.reference_id) AS act,
               c.state AS previous, coalesce(p.state, 'superseded') AS state, p.fingerprint
        FROM pairs p FULL JOIN prior c USING (claim_observation_id, decision_observation_id)
        WHERE (c.state, c.proof_fingerprint) IS DISTINCT FROM (coalesce(p.state, 'superseded'), p.fingerprint)
    ), saved AS (
        INSERT INTO knowledge.identity_candidate (claim_observation_id, decision_observation_id,
            claimant_id, subject_id, reference_id, rule_version, method, state)
        SELECT claim_observation_id, decision_observation_id, claimant, subject, act, 1, 'official_holder_attestation', state
        FROM changes
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
        DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
        RETURNING *
    ), history AS (
        INSERT INTO knowledge.identity_resolution_transition (claim_observation_id, decision_observation_id,
            rule_version, method, previous_state, current_state, origin, proof_fingerprint, evidence_basis)
        SELECT claim_observation_id, decision_observation_id, s.rule_version, s.method, c.previous, c.state,
               reason, c.fingerprint, s.method
        FROM saved s JOIN changes c USING (claim_observation_id, decision_observation_id)
        RETURNING *
    )
    INSERT INTO knowledge.official_holder_decision_evidence (transition_id, group_key, witness_observation_id,
        canonical_observation_id, alias_observation_id, canonical_appointment_id, alias_appointment_id,
        canonical_role, alias_role, citation_locator)
    SELECT t.id, p.group_key, p.witness_observation_id, p.claim_observation_id, p.decision_observation_id,
           p.canonical_appointment_id, p.alias_appointment_id, p.canonical_role, p.alias_role, p.citation_locator
    FROM history t JOIN supports p USING (claim_observation_id, decision_observation_id);
END;
$$;

CREATE FUNCTION knowledge.index_holder_appointments(batch uuid, previous uuid)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    affected text[];
BEGIN
    SELECT array_agg(DISTINCT normalized_name) INTO affected
    FROM knowledge.holder_input WHERE batch IS NULL OR batch_id IN (batch, previous);
    IF affected IS NULL THEN
        RETURN;
    END IF;

    IF previous IS NOT NULL THEN
        DELETE FROM knowledge.reconciliation_candidate_evidence e USING ingestion.observation o
        WHERE e.block_kind = 'attested-role' AND e.observation_id = o.id AND o.batch_id = previous;
    END IF;

    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', 'appointment', 'attested-role',
           sha256(convert_to(jsonb_build_array(a.identifier_authority, a.text_id, a.signed_on, a.normalized_name)::text, 'UTF8'))::text,
           sha256(convert_to(jsonb_build_array(a.subject_id, a.text_id, a.article_id, a.role)::text, 'UTF8'))::text, a.observation_id
    FROM knowledge.holder_appointment a
    JOIN ingestion.observation o ON o.id = a.observation_id AND o.assertion_kind = 'official_decision'
    WHERE batch IS NULL OR o.batch_id = batch
    ON CONFLICT DO NOTHING;

    PERFORM knowledge.reconcile_holders(affected, CASE WHEN batch IS NULL THEN 'startup_recheck'
        WHEN batch = previous THEN 'batch_rebuild' ELSE 'observation_batch' END);
END;
$$;

CREATE FUNCTION knowledge.recheck_holder_withdrawal() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    affected text[];
BEGIN
    IF NOT EXISTS (SELECT FROM changes) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(DISTINCT affected_proof.normalized_name) INTO affected FROM (
        SELECT h.normalized_name
        FROM knowledge.holder_input h
        JOIN ingestion.batch b ON b.id = h.batch_id
        JOIN changes c ON c.source = b.source
        JOIN ingestion.observation o ON o.id = h.observation_id
        WHERE c.scope = 'document' AND (
            c.external_id IN (h.text_id, h.article_id) OR EXISTS (
                SELECT FROM ingestion.withdrawn_document d
                WHERE (d.source, d.withdrawal_key) = (c.source, c.external_id) AND (
                    d.id = b.document_id OR EXISTS (SELECT FROM ingestion.observation_document l
                        WHERE (l.observation_id, l.document_id) = (o.id, d.id)))))
           OR c.scope = 'observation' AND c.external_id IN (o.external_id, o.source_record_id)
           OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key k
                      WHERE (k.observation_id, k.scope, k.external_id) = (o.id, c.scope, c.external_id))
        UNION ALL
        -- An archive may have been withdrawn through a different import.
        SELECT h.normalized_name
        FROM ingestion.official_holder_attestation h
        JOIN ingestion.holder_document_restriction restricted USING (observation_id)
        WHERE EXISTS (SELECT FROM changes WHERE scope = 'document' AND source = h.identifier_authority)
    ) affected_proof;

    PERFORM knowledge.reconcile_holders(affected, 'withdrawal');
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_holder_withdrawal AFTER INSERT ON ingestion.withdrawal
REFERENCING NEW TABLE AS changes FOR EACH STATEMENT EXECUTE FUNCTION knowledge.recheck_holder_withdrawal();

SELECT knowledge.index_holder_appointments(NULL, NULL);

CREATE OR REPLACE FUNCTION ingestion.supersede_observations(incoming uuid, invalid bigint[], restored bigint[] DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    provider text;
    retired bigint[];
    offices text[];
    mandates uuid[];
BEGIN
    IF coalesce(cardinality(invalid), 0) = 0 THEN RETURN; END IF;
    SELECT b.source INTO STRICT provider
    FROM ingestion.batch b JOIN ingestion.source s ON s.key = b.source
    WHERE b.id = incoming FOR NO KEY UPDATE OF s;
    IF EXISTS (
        SELECT FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
        WHERE o.id = ANY(invalid || restored) AND b.source <> provider
    ) THEN
        RAISE EXCEPTION 'A correction may only affect observations from its own source';
    END IF;

    WITH revoked AS (
        UPDATE ingestion.observation SET visibility = 'restricted'
        WHERE id = ANY(invalid) AND visibility = 'public'
        RETURNING id
    )
    SELECT array_agg(id) INTO retired FROM revoked;
    IF retired IS NULL THEN RETURN; END IF;

    -- Historical projections can predate the visibility check on these rows.
    DELETE FROM read_model.projected_position WHERE observation_id = ANY(retired);
    DELETE FROM read_model.projected_relationship WHERE observation_id = ANY(retired);
    DELETE FROM read_model.projected_nominal_decision WHERE observation_id = ANY(retired);
    IF restored IS NOT NULL THEN PERFORM read_model.project_nominal_decisions(NULL, restored); END IF;
    PERFORM read_model.project_identities(NULL, retired, restored);

    WITH removed AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence
        WHERE visibility_scope = 'public' AND observation_id = ANY(retired)
        RETURNING block_kind, block_value
    )
    SELECT array_agg(DISTINCT block_value::jsonb ->> 0) INTO offices
    FROM removed WHERE block_kind = 'cited-assignment';
    -- Only the actually restored readings may support (or end) an assignment.
    PERFORM knowledge.index_assignments(d.batch_id, NULL)
    FROM ingestion.nominal_decision_observation d
    JOIN read_model.projected_nominal_decision current USING (observation_id)
    JOIN ingestion.assignment_proof evidence USING (observation_id)
    WHERE d.observation_id = ANY(restored) GROUP BY d.batch_id;
    PERFORM knowledge.reconcile_assignments(offices);
    -- Retire corrected evidence immediately, including when a revision has
    -- no replacement nomination and the next projection has no holder input.
    PERFORM knowledge.index_holder_appointments(h.batch_id, NULL)
    FROM knowledge.holder_input h
    WHERE h.observation_id = ANY(restored) GROUP BY h.batch_id;
    PERFORM knowledge.reconcile_holders(ARRAY(
        SELECT DISTINCT normalized_name FROM knowledge.holder_input
        WHERE observation_id = ANY(retired)
    ), 'observation_batch');
    SELECT array_agg(DISTINCT batch_id) INTO mandates FROM ingestion.position_observation
    WHERE observation_id = ANY(retired) AND mandate_basis IS NOT NULL;
    IF mandates IS NOT NULL THEN
        PERFORM knowledge.reconcile_mandates(mandates);
    END IF;
END;
$$;

CREATE OR REPLACE VIEW read_model.official_holder_current_proof_group AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id,
       candidate.reference_id, candidate.rule_version, candidate.method,
       proof.canonical_observation_id, proof.alias_observation_id,
       NULL::text AS provider_entity_id, proof.witness_observation_id,
       proof.canonical_appointment_id, proof.alias_appointment_id, proof.citation_locator
FROM knowledge.identity_candidate AS candidate
CROSS JOIN LATERAL (
    SELECT transition.id, transition.current_state
    FROM knowledge.identity_resolution_transition AS transition
    WHERE (transition.method, transition.rule_version, transition.claim_observation_id, transition.decision_observation_id) =
          (candidate.method, candidate.rule_version, candidate.claim_observation_id, candidate.decision_observation_id)
    ORDER BY transition.id DESC LIMIT 1
) AS latest
JOIN knowledge.official_holder_decision_evidence AS proof ON proof.transition_id = latest.id
CROSS JOIN LATERAL knowledge.official_holder_attestation_match(proof.witness_observation_id) AS verified
WHERE (candidate.method, candidate.rule_version, candidate.state, latest.current_state) =
      ('official_holder_attestation', 1, 'confirmed', 'confirmed')
  AND (verified.claim_observation_id, verified.decision_observation_id, verified.canonical_appointment_id,
       verified.alias_appointment_id, verified.canonical_role, verified.alias_role, verified.citation_locator, verified.group_key) =
      (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_appointment_id,
       proof.alias_appointment_id, proof.canonical_role, proof.alias_role, proof.citation_locator, proof.group_key);

CREATE VIEW read_model.established_person_link AS
SELECT * FROM read_model.identified_person_link
UNION ALL
SELECT canonical_id, alias_id FROM read_model.career_identity
UNION ALL
SELECT canonical_id, alias_id FROM read_model.cited_identity;

-- An older decision is a competing anchor only while its proof is still visible.
CREATE FUNCTION read_model.holder_anchor_allowed(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (SELECT count(*) FROM read_model.projected_identity p
            WHERE p.entity_id IN (canonical, alias) AND read_model.observation_is_published(p.observation_id)) = 2
       AND NOT EXISTS (SELECT FROM read_model.established_person_link WHERE alias_id = canonical)
       AND NOT EXISTS (SELECT FROM read_model.established_person_link
                       WHERE alias_id = alias AND canonical_id <> canonical);
$$;

CREATE VIEW read_model.holder_support AS
SELECT p.* FROM read_model.official_holder_current_proof_group p
WHERE read_model.holder_anchor_allowed(p.canonical_id, p.alias_id);

DO $$
BEGIN
    IF to_regclass('knowledge.identity_exclusion') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.official_holder_publishable_proof_group AS
        SELECT proof.* FROM read_model.official_holder_current_proof_group AS proof
        WHERE NOT EXISTS (
            SELECT FROM knowledge.identity_publication_link AS prior
            CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(
                prior.canonical_id, prior.alias_id, true, ARRAY['official_holder_attestation']
            ) AS still_supported
            WHERE prior.method <> 'official_holder_attestation' AND (
                prior.alias_id = proof.canonical_id OR
                (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id)
            )
        );
        CREATE OR REPLACE VIEW read_model.holder_support AS
        SELECT p.* FROM read_model.official_holder_publishable_proof_group p
        WHERE read_model.holder_anchor_allowed(p.canonical_id, p.alias_id)
          AND NOT read_model.identity_link_excluded(p.canonical_id, p.alias_id)
          AND read_model.identity_link_allows_publication(p.canonical_id, p.alias_id);
    ELSE
        CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
        SELECT subject_id AS alias_id FROM knowledge.identity_candidate
        WHERE state = 'confirmed' AND (
            (rule_version = 1 AND method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment',
                                              'official_holder_attestation'))
            OR (method, rule_version) = ('nominal_document', 3));

        CREATE OR REPLACE VIEW read_model.search_alias AS
        SELECT claimant_id AS alias_id, subject_id AS canonical_id FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('exact_legal_unit_siren', 1, 'confirmed')
        UNION ALL
        SELECT subject_id, claimant_id FROM knowledge.identity_candidate
        WHERE state = 'confirmed' AND (
            (rule_version = 1 AND method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment',
                                              'official_holder_attestation'))
            OR (method, rule_version) = ('nominal_document', 3));
    END IF;
END;
$$;

CREATE VIEW read_model.holder_identity AS
SELECT DISTINCT ON (p.canonical_id, p.alias_id)
       p.canonical_id, p.alias_id, p.method, p.rule_version, p.reference_id,
       p.canonical_observation_id, p.alias_observation_id
FROM read_model.holder_support p
ORDER BY p.canonical_id, p.alias_id, p.reference_id, p.canonical_observation_id, p.alias_observation_id;

CREATE OR REPLACE VIEW read_model.current_person_link AS
SELECT * FROM read_model.established_person_link
UNION ALL
SELECT canonical_id, alias_id FROM read_model.holder_identity;

CREATE FUNCTION read_model.holder_pieces(canonical uuid, alias uuid)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text,
              title text, excerpt text, context_excerpt text, signature_excerpt text, citation_locator text)
LANGUAGE sql STABLE STRICT ROWS 3 SET jit = off AS $$
    SELECT DISTINCT piece.ordinal, piece.kind, o.id, o.locator, coalesce(h.signature_locator, d.context_locator),
           coalesce((SELECT ref FROM unnest(o.document_references) ref
                     WHERE right(ref, length(d.article_id)) = d.article_id LIMIT 1), o.document_references[1]),
           coalesce(h.title, d.title), coalesce(h.article_excerpt, d.excerpt), d.context_excerpt, h.signature_excerpt,
           CASE WHEN h.observation_id IS NOT NULL THEN p.citation_locator END
    FROM read_model.holder_support p
    CROSS JOIN LATERAL (VALUES
        (1, 'appointment', p.canonical_appointment_id),
        (2, 'appointment', p.alias_appointment_id),
        (3, 'official_holder_attestation', p.witness_observation_id)
    ) piece(ordinal, kind, id)
    JOIN ingestion.observation o ON o.id = piece.id
    LEFT JOIN ingestion.nominal_decision_observation d ON d.observation_id = o.id
    LEFT JOIN ingestion.official_holder_attestation h ON h.observation_id = o.id
    WHERE (p.canonical_id, p.alias_id) = (canonical, alias);
$$;
