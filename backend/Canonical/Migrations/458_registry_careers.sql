-- Only a private search key. Test the same withdrawal aliases as for public
-- observations, without making the proposed role or employer public.
CREATE FUNCTION knowledge.career_lead_current(piece bigint) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = o.id
        WHERE o.id = piece AND btrim(o.locator) <> ''
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document
                          WHERE id IN (b.document_id, linked.document_id) OFFSET 0)
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal w
              WHERE w.source = b.source AND w.scope = 'observation'
                AND w.external_id IN (o.external_id, o.source_record_id))
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_withdrawal_key k
              JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) = (b.source, k.scope, k.external_id)
              WHERE k.observation_id = o.id)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_exclusion_group m
              JOIN ingestion.withdrawal_group w ON (w.source, w.group_key) = (b.source, m.group_key)
              WHERE m.observation_id = o.id AND NOT (coalesce(m.member_key, o.external_id) = ANY(w.retained_keys))));
$$;

-- Token normalization removes punctuation. A terminal plus distinguishes
-- employers even when the remaining words and the holder coincide.
CREATE OR REPLACE FUNCTION read_model.mobility_employer_terminal_plus_matches(left_label text, right_label text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT (left_label COLLATE pg_catalog.pg_unicode_fast ~ '[+][[:space:]]*$') =
           (right_label COLLATE pg_catalog.pg_unicode_fast ~ '[+][[:space:]]*$');
$$;

-- A signed appointment and a completed exercise are reconciled by the mandate
-- rule. Look up both later witnesses in its holder/institution index. The plan
-- only supplies search keys. In particular it cannot serve as employment.
CREATE VIEW knowledge.registry_career_input AS
WITH offices AS MATERIALIZED (
    SELECT link.claim_observation_id AS appointment, link.decision_observation_id AS former,
           holder.entity_id AS anchor, holder.observation_id AS actor, holder.normalized_name AS holder, applicant.normalized_name_parts AS parts,
           office.effective_to AS ended, role.observation_id AS intent, business.observation_id AS firm,
           opinion.observed_on AS issued, role.normalized_title AS title, business.normalized_name AS label, business.display_name AS printed,
           mandate.source, mandate.producer, mandate.sha256, mandate.url, role.temporal_status AS status
    FROM read_model.mandate_identity AS link
    JOIN knowledge.mandate_input AS mandate ON mandate.observation_id = link.claim_observation_id
    JOIN ingestion.position_observation AS office ON office.observation_id = link.decision_observation_id
    JOIN read_model.projected_identity AS holder ON holder.entity_id = link.subject_id
    JOIN ingestion.person_observation AS applicant ON applicant.observation_id = holder.observation_id
    JOIN ingestion.position_observation AS role
      ON (role.batch_id, role.person_key) = (office.batch_id, office.person_key)
    JOIN ingestion.organization_observation AS business
      ON (business.batch_id, business.source_entity_id) = (role.batch_id, role.organization_key)
    JOIN ingestion.observation AS opinion ON opinion.id = role.observation_id
    WHERE mandate.basis = 'Appointment' AND office.position_kind = 'ministerial_cabinet'
      AND office.temporal_status = 'ended' AND office.effective_to <= opinion.observed_on
      AND role.position_kind = 'professional_affiliation' AND role.normalized_title <> '' AND NOT role.temporal_conflict
      AND business.normalized_name <> '' AND holder.normalized_name <> ''
      AND ((role.temporal_status = 'planned' AND opinion.assertion_kind IN ('official_record','assertion')
            AND role.effective_from IS NULL AND role.effective_to IS NULL
            AND business.organization_kind = 'documented_organization' AND business.sector IN ('unknown','private')
            AND knowledge.career_lead_current(role.observation_id) AND knowledge.career_lead_current(business.observation_id))
        OR (role.temporal_status = 'observed_current' AND opinion.assertion_kind = 'official_record'
            AND coalesce(role.effective_from_precision, 'day') = 'day' AND role.effective_to IS NULL
            AND role.effective_from > office.effective_to AND role.effective_from <= opinion.observed_on
            AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = role.observation_id OFFSET 0)
            AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = business.observation_id OFFSET 0)))
), branches AS MATERIALIZED (
    SELECT o.intent, relation.observation_id AS branch, child.normalized_name AS name, child.display_name AS printed
    FROM offices o
    JOIN ingestion.organization_observation parent ON parent.observation_id = o.firm
    JOIN ingestion.relationship_observation relation
      ON (relation.batch_id, relation.object_key) = (parent.batch_id, parent.source_entity_id)
    JOIN ingestion.organization_observation child
      ON (child.batch_id, child.source_entity_id) = (relation.batch_id, relation.subject_key)
    JOIN ingestion.public_observation AS grouping ON grouping.id = relation.observation_id
    JOIN ingestion.public_observation AS department ON department.id = child.observation_id
    JOIN ingestion.public_observation AS company ON company.id = parent.observation_id
    WHERE relation.relationship_type = 'PART_OF' AND child.normalized_name <> parent.normalized_name
      AND grouping.assertion_kind = 'official_record' AND grouping.observed_on = o.issued
      AND (company.locator, department.locator) = (grouping.locator, grouping.locator)
      AND (company.assertion_kind, department.assertion_kind) = ('official_record','official_record')
), roles AS MATERIALIZED (
    SELECT office.*, posted.observation_id AS position_id, posted.position_kind, posted.temporal_status,
           posted.effective_from, posted.effective_from_precision, posted.normalized_title, hearing.hearing_on, branch.branch,
           person.entity_id AS person_id, person.observation_id AS person_proof, firm.entity_id AS company_id,
           firm.observation_id AS company_proof, proof.assertion_kind,
           coalesce(proof.observed_on, least(doc.published_on, (doc.collected_at AT TIME ZONE 'Europe/Paris')::date)) AS observed_on,
           doc.source AS publisher, doc.producer AS author, doc.sha256 AS digest, doc.url AS location
    FROM offices AS office
    CROSS JOIN LATERAL (
        SELECT array_agg(ROW('holder-organization',
            jsonb_build_array(office.holder, coalesce(attested.representative, org.entity_id::text))::text
        )::knowledge.reconciliation_block_key) AS blocks
        FROM read_model.projected_identity AS org
        LEFT JOIN knowledge.reconciliation_candidate_evidence AS attested
          ON (attested.observation_id, attested.visibility_scope, attested.target_kind, attested.block_kind) =
             (org.observation_id, 'public', 'organization', 'attested')
        WHERE org.kind = 'organization' AND org.normalized_name IN (
            SELECT office.label UNION ALL SELECT name FROM branches WHERE intent = office.intent)
    ) AS employers
    CROSS JOIN LATERAL (
        SELECT representative, count(*) OVER () AS targets
        FROM knowledge.reconciliation_candidates('public', 'person', employers.blocks, office.anchor::text)
    ) AS hit
    JOIN read_model.projected_identity AS person ON person.entity_id = hit.representative::uuid
    JOIN ingestion.person_observation AS named ON named.observation_id = person.observation_id
    JOIN read_model.projected_position AS job ON job.person_id = person.entity_id
    JOIN ingestion.position_observation AS posted ON posted.observation_id = job.observation_id
    JOIN read_model.projected_identity AS firm ON firm.entity_id = job.organization_id
    LEFT JOIN branches branch ON (branch.intent, branch.name) = (office.intent, firm.normalized_name)
    LEFT JOIN read_model.hearing AS hearing ON hearing.observation_id = posted.observation_id
    JOIN ingestion.public_observation AS proof ON proof.id = posted.observation_id
    LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
    JOIN ingestion.document AS doc ON doc.id = coalesce(linked.document_id, job.document_id)
    WHERE hit.targets <= 20 AND person.normalized_name = office.holder AND named.normalized_name_parts = office.parts
      AND (firm.normalized_name = office.label OR branch.branch IS NOT NULL) AND NOT posted.temporal_conflict
      AND read_model.mobility_employer_terminal_plus_matches(coalesce(branch.printed, office.printed), firm.display_name)
      AND posted.temporal_status <> 'planned' AND posted.normalized_title <> ''
      AND posted.position_kind IN ('lobbying_representative','registered_management','professional_affiliation','institutional_relations')
      AND knowledge.candidate_is_current('person', posted.observation_id, NULL)
), unique_roles AS (
    -- An unchecked second registration is still a contender. Count its
    -- declared position once even if two appointments support the applicant.
    SELECT anchor, intent, min(position_id) AS position_id
    FROM roles WHERE position_kind IN ('lobbying_representative','registered_management')
      AND assertion_kind = 'declaration' AND branch IS NULL
    GROUP BY anchor, intent HAVING count(DISTINCT position_id) = 1
), registrations AS MATERIALIZED (
    SELECT r.*, unit.canonical_observation_id AS registration, unit.siren
    FROM roles AS r JOIN unique_roles USING (anchor, intent, position_id)
    JOIN read_model.lobbying_legal_unit_identity_evidence AS unit
      ON (unit.alias_id, unit.alias_observation_id) = (r.company_id, r.company_proof)
    JOIN ingestion.organization_observation AS legal ON legal.observation_id = unit.canonical_observation_id
    WHERE legal.normalized_name = r.label
      AND read_model.mobility_employer_terminal_plus_matches(r.printed, legal.display_name)
)
SELECT r.anchor, r.actor, r.appointment, r.former, r.registration, r.siren, r.person_id AS representative,
       r.person_proof AS representative_proof, r.position_id AS registry_role, r.company_proof AS registry_org,
       r.intent AS plan, r.firm AS plan_org, job.person_id AS witness, job.person_proof AS witness_proof,
       job.position_id AS employment, job.company_proof AS employer, job.branch
FROM registrations AS r
JOIN roles AS job ON (job.appointment, job.former, job.intent) = (r.appointment, r.former, r.intent)
JOIN ingestion.observation AS notice ON notice.id = r.intent
JOIN ingestion.batch AS batch ON batch.id = notice.batch_id
LEFT JOIN ingestion.observation_document AS attachment ON attachment.observation_id = notice.id
JOIN ingestion.document AS opinion ON opinion.id = coalesce(attachment.document_id, batch.document_id)
WHERE r.status = 'planned'
  AND job.position_kind IN ('professional_affiliation','institutional_relations')
  AND job.assertion_kind IN ('declaration','official_record') AND job.normalized_title = r.title
  AND job.person_id <> r.person_id AND job.publisher NOT IN (opinion.source, r.publisher, r.source)
  AND job.author NOT IN (opinion.producer, r.author, r.producer) AND job.digest NOT IN (opinion.sha256, r.digest, r.sha256)
  AND job.location NOT IN (opinion.url, r.location, r.url)
  AND CASE WHEN r.position_kind = 'registered_management' THEN
          job.branch IS NOT NULL AND job.hearing_on IS NOT NULL AND r.normalized_title = r.title
      ELSE job.branch IS NULL END
  AND CASE WHEN job.hearing_on IS NOT NULL THEN
          job.assertion_kind = 'official_record' AND job.hearing_on > greatest(r.issued, r.ended)
          AND job.hearing_on <= job.observed_on
      ELSE job.effective_from > greatest(r.issued, r.ended) AND job.effective_from <= job.observed_on
          AND coalesce(job.effective_from_precision, 'day') = 'day' AND job.temporal_status = 'observed_current' END
UNION ALL
SELECT r.anchor, r.actor, r.appointment, r.former, r.registration, r.siren, r.person_id, r.person_proof,
       r.position_id, r.company_proof, NULL, NULL, r.anchor, r.actor, r.intent, r.firm, NULL
FROM registrations AS r
WHERE r.position_kind = 'lobbying_representative'
  AND r.status = 'observed_current' AND r.normalized_title = r.title;

-- Persist the complete witness for each change of verdict or support set.
-- The two endpoints of a report share the same witness. A repeated report
-- can support the registry person without choosing an arbitrary report.
CREATE TABLE knowledge.career_support (
    transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition(id),
    evidence knowledge.registry_career_input NOT NULL
);
CREATE INDEX career_support_transition ON knowledge.career_support(transition_id);
DO $$
BEGIN
    IF to_regclass('knowledge.identity_resolution_rule') IS NOT NULL THEN
        INSERT INTO knowledge.identity_resolution_rule(method, rule_version, claimant_competition, require_distinct_documents)
        VALUES ('signed_mandate_employment', 1, 'matching_scope', true);
    END IF;
END;
$$;

-- Both proof formats use the same arbitration, transition history and
-- replay test. The scope distinguishes competing management seats.
CREATE TYPE knowledge.career_pair AS (
    anchor uuid, actor bigint, alias uuid, person bigint, reference_id text, fingerprint bytea, scope text, valid boolean
);
CREATE VIEW knowledge.registry_decision AS
SELECT NULL::bigint AS transition_id, NULL::bigint AS actor, NULL::bigint AS witness, NULL::bigint AS employment
WHERE false;
DO $$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NOT NULL THEN
        CREATE OR REPLACE VIEW knowledge.registry_decision AS
        SELECT transition_id, (proof).canonical_observation_id AS actor, (proof).publisher_person_observation_id AS witness,
               (proof).publisher_position_observation_id AS employment
        FROM knowledge.lobbying_documented_decision_evidence
        WHERE (proof).registry_role_kind IS NOT NULL;
    END IF;
END;
$$;

CREATE FUNCTION knowledge.record_career_changes(rule text, pairs knowledge.career_pair[], reason text)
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

-- Every admission, withdrawal and scoped rebuild already invokes this hook,
-- under the same advisory lock. Never scan the registry for unrelated changes.
ALTER FUNCTION knowledge.reconcile_mandates(uuid[], text, text) RENAME TO reconcile_dated_mandates;
CREATE FUNCTION knowledge.reconcile_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
    withdrawn_key text DEFAULT NULL) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    rule constant text := 'signed_mandate_employment';
BEGIN
    PERFORM knowledge.reconcile_dated_mandates(changed_batches, withdrawal_kind, withdrawn_key);
    IF NOT EXISTS (
        SELECT FROM ingestion.position_observation
        WHERE batch_id = ANY(changed_batches) AND position_kind IN
            ('ministerial_cabinet','professional_affiliation','institutional_relations','lobbying_representative','registered_management')
        UNION ALL
        SELECT FROM ingestion.legal_unit_observation WHERE batch_id = ANY(changed_batches)
    ) THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF NOT EXISTS (SELECT FROM knowledge.identity_candidate WHERE method = rule AND state <> 'superseded')
       AND NOT EXISTS (SELECT FROM knowledge.identity_candidate
                       WHERE method = 'dated_mandate' AND state = 'confirmed') THEN RETURN; END IF;

    WITH witnesses AS MATERIALIZED (
        SELECT r AS evidence, r.anchor, r.actor, r.siren, endpoint.*
        FROM knowledge.registry_career_input AS r
        CROSS JOIN LATERAL (
            SELECT r.representative AS alias, r.representative_proof AS person
            UNION ALL SELECT r.witness, r.witness_proof WHERE r.anchor <> r.witness
        ) AS endpoint
    ), proposals AS (
        SELECT anchor, actor, alias, person, 'siren:' || min(siren) AS reference_id,
               sha256(convert_to(jsonb_agg(DISTINCT to_jsonb(evidence) ORDER BY to_jsonb(evidence))::text, 'UTF8')) AS fingerprint,
               NULL::text AS scope, count(DISTINCT siren) = 1 AS valid
        FROM witnesses w GROUP BY anchor, actor, alias, person
    )
    INSERT INTO knowledge.career_support(transition_id, evidence)
    SELECT t.transition_id, w.evidence
    FROM knowledge.record_career_changes(rule, ARRAY(SELECT ROW(p.*)::knowledge.career_pair FROM proposals p),
        CASE WHEN withdrawal_kind IS NULL THEN 'observation_batch' ELSE 'withdrawal' END) AS t
    JOIN witnesses w ON (t.actor_id, t.person_id) = (w.actor, w.person);
END;
$$;

-- An archive can also receive a new registry edition before the nominal
-- appointments have been remapped. Its qualified selectors supply witnesses
-- from observations, even if all career decisions have to be reconstructed.
CREATE OR REPLACE FUNCTION knowledge.recheck_registry_careers(edition uuid) RETURNS boolean
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_mandates(ARRAY[edition]);
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN true;
    END IF;
    IF knowledge.lobbying_career_publication_pending() THEN
        RETURN false;
    END IF;
    PERFORM knowledge.rebuild_lobbying_proofs(source)
    FROM (SELECT DISTINCT owner.source FROM knowledge.identity_candidate AS link
          JOIN knowledge.identity AS owner ON owner.id = link.claimant_id
          WHERE link.method = 'documented_lobbying_career' AND link.state = 'confirmed') AS holders;
    CREATE TEMP TABLE eligible_reports ON COMMIT DROP AS
    SELECT recent.*,NULL::bigint AS branch_relationship_observation_id FROM knowledge.lobbying_recent_mobility_candidates() recent;
    RETURN NOT knowledge.lobbying_career_publication_pending();
END;
$$;

CREATE FUNCTION knowledge.project_registry_careers() RETURNS boolean
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    changed uuid[];
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN true;
    END IF;
    INSERT INTO eligible_reports SELECT * FROM knowledge.lobbying_branch_management_candidates();
    CREATE TEMP TABLE reevaluated ON COMMIT DROP AS
    SELECT proof.evidence AS proof,(proof.evidence).canonical_id AS canonical_id,(proof.evidence).alias_id AS alias_id,
           proof.competition_scope, proof.planned_position_observation_id AS plan,
           proof.planned_organization_observation_id AS company, proof.legal_organization_observation_id AS unit,
           proof.branch_relationship_observation_id AS branch, knowledge.lobbying_documentary_registry_person(proof.evidence) AS registrant,
           knowledge.lobbying_identity_proof_fingerprint(proof.evidence, proof.planned_position_observation_id,
               proof.planned_organization_observation_id, proof.legal_organization_observation_id,
               proof.branch_relationship_observation_id) AS fingerprint
    FROM knowledge.lobbying_documented_candidates_from_reports(ARRAY(SELECT ROW(report.*)::knowledge.lobbying_report_witness FROM eligible_reports report)) proof
    WHERE (proof.evidence).registry_role_kind IS NOT NULL AND
        (proof.planned_position_observation_id IS NULL OR proof.legal_organization_observation_id IS NOT NULL);

    CREATE TEMP TABLE registry_roles ON COMMIT DROP AS
    SELECT planned_position_observation_id AS planned_role,
           (proof).registry_position_observation_id AS registry_position_proof
    FROM eligible_reports;

    CREATE TEMP TABLE amended ON COMMIT DROP AS
    SELECT t.transition_id, r.*
    FROM knowledge.record_career_changes('documented_lobbying_career', ARRAY(
        SELECT ROW(canonical_id, (proof).canonical_observation_id, alias_id, (proof).alias_observation_id,
               'siren:' || (proof).siren, fingerprint, competition_scope, registrant IS NOT NULL)::knowledge.career_pair
        FROM reevaluated), 'deferred_recheck') AS t
    JOIN reevaluated r ON ((r.proof).canonical_observation_id, (r.proof).alias_observation_id) = (t.actor_id, t.person_id);

    INSERT INTO knowledge.lobbying_documented_decision_evidence(transition_id, proof)
    SELECT transition_id, proof FROM amended;
    INSERT INTO knowledge.lobbying_mobility_decision_evidence
        (transition_id, planned_position_observation_id, planned_organization_observation_id,
         legal_organization_observation_id, branch_relationship_observation_id)
    SELECT transition_id, plan, company, unit, branch FROM amended WHERE unit IS NOT NULL;
    INSERT INTO knowledge.lobbying_employer_registry_person_evidence(transition_id, registry_person_observation_id)
    SELECT transition_id, registrant FROM amended WHERE registrant IS NOT NULL;
    INSERT INTO knowledge.identity_resolution_dependency(transition_id, supporting_transition_id)
    SELECT a.transition_id, support.id
    FROM amended a
    CROSS JOIN LATERAL knowledge.cabinet_appointment_identity_inputs(
        a.canonical_id, CASE WHEN NOT knowledge.is_lobbying_attested_employment((a.proof).publisher_position_observation_id)
                             THEN (a.proof).cabinet_decision_observation_id END) AS support(id)
    UNION
    SELECT a.transition_id, latest.id
    FROM amended a
    JOIN knowledge.identity_candidate AS link ON (link.method, link.rule_version, link.claim_observation_id,
        link.decision_observation_id, link.reference_id, link.state) = ('exact_legal_unit_siren', 1,
        coalesce(a.unit, (a.proof).publisher_organization_observation_id),
        (a.proof).registry_organization_observation_id, (a.proof).siren, 'confirmed')
    CROSS JOIN LATERAL knowledge.identity_latest_transition(link.method, link.rule_version,
        link.claim_observation_id, link.decision_observation_id) latest
    WHERE latest.current_state = 'confirmed';

    SELECT array_agg(DISTINCT alias_id) INTO changed FROM amended;
    IF changed IS NOT NULL THEN
        DELETE FROM knowledge.lobbying_documented_identity_link WHERE alias_id = ANY(changed);
        PERFORM knowledge.reconcile_graph_documentary_position_pairs(changed);
        INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
        SELECT unnest(changed) ORDER BY 1 ON CONFLICT DO NOTHING;
    END IF;
    RETURN NOT knowledge.lobbying_career_publication_pending();
END;
$$;

CREATE FUNCTION knowledge.career_support_current(p knowledge.registry_career_input)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT NOT EXISTS (
      SELECT FROM unnest(ARRAY[p.actor, p.appointment, p.former,
          p.representative_proof, p.registry_role, p.registry_org,
          p.employment, p.employer, p.witness_proof, p.branch]) AS piece(id)
      WHERE id IS NOT NULL AND NOT EXISTS (
          SELECT FROM ingestion.public_observation AS current
          JOIN ingestion.batch AS b ON b.id = current.batch_id
          JOIN knowledge.published_revision AS published
            ON (published.source, published.scope, published.revision) = (b.source, b.publication_scope, b.revision)
          WHERE current.id = piece.id AND published.visible OFFSET 0))
  AND (p.plan IS NULL OR (knowledge.career_lead_current(p.plan)
       AND knowledge.career_lead_current(p.plan_org)))
  AND EXISTS (
      SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS unit
      WHERE (unit.canonical_observation_id, unit.alias_observation_id) =
            (p.registration, p.registry_org));
$$;

CREATE VIEW knowledge.current_career_support AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.reference_id,
       d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
       (s.evidence).registry_role, (s.evidence).registry_org, (s.evidence).employment, (s.evidence).employer,
       (s.evidence).witness_proof AS witness, (s.evidence).former, (s.evidence).appointment, (s.evidence).registration,
       (s.evidence).plan, (s.evidence).plan_org, (s.evidence).branch, (s.evidence).representative_proof AS registrant
FROM knowledge.identity_candidate AS d
CROSS JOIN LATERAL (
    SELECT id, current_state FROM knowledge.identity_resolution_transition AS t
    WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
          (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
    ORDER BY t.id DESC LIMIT 1
) AS recent
JOIN knowledge.career_support AS s ON s.transition_id = recent.id
WHERE (d.method, d.rule_version, d.state, recent.current_state) = ('signed_mandate_employment', 1, 'confirmed', 'confirmed')
  AND knowledge.career_support_current(s.evidence);

-- Archived decisions retain the original nominal act and issuer. The existing
-- publisher checks the latest transition, invalidations, exclusions and cycles.
CREATE VIEW read_model.career_identity AS
SELECT DISTINCT canonical_id, alias_id, 'lobbying_documented_cabinet'::text AS method, 2 AS rule_version,
       reference_id, canonical_observation_id, alias_observation_id
FROM knowledge.current_career_support;

CREATE VIEW knowledge.career_piece AS
SELECT * FROM knowledge.current_career_support;

CREATE VIEW knowledge.career_act AS
SELECT NULL::bigint AS observation_id, NULL::text AS authority, NULL::text AS signature,
       NULL::text AS context_locator, NULL::text AS text_id, NULL::text AS article_id WHERE false;

DO $$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.career_identity AS
        SELECT DISTINCT canonical_id, alias_id, 'lobbying_documented_cabinet'::text AS method, 2 AS rule_version,
               reference_id, canonical_observation_id, alias_observation_id
        FROM knowledge.current_career_support
        UNION ALL
        SELECT p.canonical_id, p.alias_id, v.method, v.rule_version, v.reference_id,
               v.canonical_observation_id, v.alias_observation_id
        FROM knowledge.identity_publication_link AS p
        CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id) AS v
        WHERE p.method = 'documented_lobbying_career'
          AND v.method IN ('lobbying_documented_cabinet', 'lobbying_documented_management')
          AND read_model.identity_link_allows_publication(p.canonical_id, p.alias_id);

        CREATE OR REPLACE VIEW knowledge.career_piece AS
        SELECT * FROM knowledge.current_career_support
        UNION ALL
        SELECT e.canonical_id, e.alias_id, 'siren:' || (proof).siren, (proof).canonical_observation_id, (proof).alias_observation_id,
               (proof).registry_position_observation_id, (proof).registry_organization_observation_id,
               (proof).publisher_position_observation_id, (proof).publisher_organization_observation_id,
               (proof).publisher_person_observation_id, (proof).former_position_observation_id,
               (proof).cabinet_decision_observation_id, m.legal_organization_observation_id,
               m.planned_position_observation_id, m.planned_organization_observation_id,
               m.branch_relationship_observation_id, knowledge.lobbying_documentary_registry_person(proof)
        FROM knowledge.lobbying_confirmed_decision_evidence AS e
        LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS m USING (transition_id)
        WHERE (proof).registry_role_kind IS NOT NULL;

        CREATE OR REPLACE VIEW knowledge.career_act AS
        SELECT observation_id, cabinet_issuer->>'authorityLocator' AS authority, cabinet_issuer->>'signatureLocator' AS signature,
               context_locator, text_id, article_id
        FROM ingestion.nominal_decision_observation;
    ELSE
        CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
        SELECT subject_id AS alias_id FROM knowledge.identity_candidate
        WHERE method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment')
          AND rule_version = 1 AND state = 'confirmed';

        CREATE OR REPLACE VIEW read_model.search_alias AS
        SELECT claimant_id AS alias_id, subject_id AS canonical_id FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('exact_legal_unit_siren', 1, 'confirmed')
        UNION ALL
        SELECT subject_id, claimant_id FROM knowledge.identity_candidate
        WHERE method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'signed_mandate_employment')
          AND rule_version = 1 AND state = 'confirmed';
    END IF;
END;
$$;

ALTER VIEW read_model.current_person_link RENAME TO identified_person_link;
CREATE VIEW read_model.current_person_link AS
SELECT * FROM read_model.identified_person_link
UNION ALL
SELECT canonical_id, alias_id FROM read_model.career_identity;

CREATE FUNCTION read_model.career_proof_pieces(canonical uuid, alias uuid)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT DISTINCT entry.ordinal, entry.kind, entry.id,
           CASE WHEN entry.kind = 'appointment_issuer' THEN act.authority END,
           CASE WHEN entry.kind = 'appointment_issuer' THEN act.signature
                WHEN entry.kind = 'appointment' THEN act.context_locator END,
           CASE WHEN entry.kind = 'appointment_issuer' THEN 'https://www.legifrance.gouv.fr/jorf/id/' || act.text_id
                WHEN entry.kind = 'appointment' AND act.article_id ~ '^JORFARTI[0-9]{12}$'
                    THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || act.article_id
                WHEN entry.ordinal IN (1, 2, 15) THEN
                    'https://www.hatvp.fr/fiche-organisation/?organisation=' || substr(c.reference_id, 7) END
    FROM knowledge.career_piece AS c
    JOIN ingestion.position_observation AS registry ON registry.observation_id = c.registry_role
    JOIN ingestion.position_observation AS employer ON employer.observation_id = c.employment
    JOIN ingestion.batch AS publisher ON publisher.id = employer.batch_id
    JOIN ingestion.observation AS proof ON proof.id = c.employment
    LEFT JOIN knowledge.career_act AS act ON act.observation_id = c.appointment
    CROSS JOIN LATERAL (
        SELECT CASE WHEN publisher.source = 'employer-affiliation' THEN 'cabinet_employer'
                    WHEN employer.affiliation_identity_role = 'mention' AND proof.assertion_kind = 'declaration'
                        THEN 'cabinet_publication' ELSE 'cabinet_report' END AS prefix
    ) AS item
    CROSS JOIN LATERAL (VALUES
        (1, CASE WHEN registry.position_kind = 'registered_management' THEN 'lobbying_registry_management'
                 ELSE 'lobbying_registry_representation' END, c.registry_role),
        (2, 'lobbying_registry_organization', c.registry_org),
        (3, CASE WHEN c.appointment IS NULL THEN 'publisher_management' WHEN c.witness = c.canonical_observation_id
                 THEN 'cabinet_mobility_employment' ELSE item.prefix || '_role' END, c.employment),
        (4, CASE WHEN c.appointment IS NULL THEN 'publisher_siren' WHEN c.registration IS NULL
                 THEN 'cabinet_registry_siren' ELSE item.prefix || '_organization' END, c.employer),
        (5, CASE WHEN c.appointment IS NULL THEN 'publisher_biography' WHEN c.witness = c.canonical_observation_id
                 THEN 'cabinet_mobility_opinion' ELSE item.prefix || '_actor' END, c.witness),
        (6, CASE WHEN c.appointment IS NULL THEN 'former_ministerial_office' ELSE 'former_ministerial_cabinet' END, c.former),
        (9, 'appointment', c.appointment), (10, 'cabinet_registry_siren', c.registration),
        (11, 'appointment_issuer', CASE WHEN act.authority IS NOT NULL THEN c.appointment END),
        (12, 'documented_organization_branch', c.branch),
        (15, 'lobbying_registry_actor', CASE WHEN c.alias_observation_id <> c.registrant THEN c.registrant END)
    ) AS entry(ordinal, kind, id)
    WHERE c.canonical_id = $1 AND c.alias_id = $2 AND entry.id IS NOT NULL;
$$;

-- The historical directory omits independently published editions. Only
-- restore the scopes of the original public career pieces. Person, role and
-- relationship visibility is still checked by their respective public views.
CREATE VIEW read_model.career_revision AS
SELECT source, revision FROM read_model.directory_current_revision
UNION
SELECT b.source, b.revision
FROM ingestion.batch AS b
JOIN ingestion.source_scope AS accepted
  ON (accepted.source, accepted.scope, accepted.revision) = (b.source, b.publication_scope, b.revision)
JOIN knowledge.scope_projection AS published
  ON (published.source, published.scope, published.revision) = (b.source, b.publication_scope, b.revision)
WHERE NOT b.native_publication AND b.publication_scope <> '' AND b.source <> 'entreprises'
  AND EXISTS (
      -- Losing a joint identity cannot revoke a still-public role from one source.
      SELECT FROM knowledge.registry_decision AS c
      JOIN knowledge.identity_resolution_transition AS t ON t.id = c.transition_id AND t.current_state = 'confirmed'
      JOIN ingestion.observation AS o ON o.id IN (c.actor, c.witness, c.employment)
      WHERE o.batch_id = b.id);
