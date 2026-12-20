CREATE TABLE ingestion.professional_publication_window (
    source text NOT NULL CHECK (btrim(source) <> ''),
    starts_on date NOT NULL,
    ends_on date NOT NULL CHECK (ends_on BETWEEN starts_on AND starts_on + 30),
    complete boolean NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    split_at timestamptz,
    checked_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    PRIMARY KEY (source, starts_on, ends_on)
);

-- A reviewed publication is a dated attestation. Its editorial origin and
-- optional legal notice are distinct, independently withdrawable documents.
CREATE TABLE ingestion.professional_publication_receipt (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch(id),
    input_id bigint UNIQUE NOT NULL REFERENCES ingestion.document(id),
    publication_key text NOT NULL,
    publisher_id bigint REFERENCES ingestion.document(id),
    CHECK (input_id IS DISTINCT FROM publisher_id)
);
CREATE INDEX professional_publication_edition ON ingestion.professional_publication_receipt(publication_key);
CREATE INDEX professional_publication_publisher ON ingestion.professional_publication_receipt(publisher_id)
    WHERE publisher_id IS NOT NULL;

-- The old statement remains a citable observation. Only its role in the
-- current projection and in active corroborations is superseded.
CREATE VIEW ingestion.revised_position AS
SELECT r.previous_id AS observation_id FROM ingestion.position_revision v
JOIN knowledge.position_relation r ON r.id = v.relation_id
WHERE r.verdict = 'rectification' AND r.reason IS NULL AND r.previous_id IS NOT NULL;
CREATE INDEX position_relation_target ON knowledge.position_relation(previous_id)
    WHERE verdict = 'rectification' AND reason IS NULL;

-- Physical identifiers do not order editions delivered out of sequence.
CREATE OR REPLACE FUNCTION read_model.position_revision_evidence(observation bigint)
RETURNS jsonb LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    WITH RECURSIVE chain AS (
        SELECT r.previous_id, r.changed_fields, 1 AS depth, ARRAY[v.observation_id,r.previous_id] AS visited
        FROM ingestion.position_revision v
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE v.observation_id = coalesce(
            (SELECT h.origin_id FROM ingestion.position_history h WHERE h.observation_id = $1), $1)
        UNION ALL
        SELECT r.previous_id, r.changed_fields, c.depth + 1, array_append(c.visited,r.previous_id)
        FROM chain c JOIN ingestion.position_revision v ON v.observation_id = c.previous_id
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE NOT (r.previous_id = ANY(c.visited))
    )
    SELECT jsonb_agg(jsonb_build_object(
        'title', d.title, 'producer', d.producer, 'url', d.url, 'license', d.license,
        'sha256', d.sha256, 'locator', o.locator, 'version', d.version,
        'collectedAt', d.collected_at, 'publishedAt', d.published_on,
        'correctedFields', c.changed_fields) ORDER BY c.depth)
    FROM chain c
    JOIN LATERAL (SELECT locator FROM ingestion.public_observation WHERE id = c.previous_id LIMIT 1) o ON true
    JOIN ingestion.observation_document l ON l.observation_id = c.previous_id
    JOIN ingestion.document d ON d.id = l.document_id
    WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
$$;

CREATE VIEW knowledge.professional_appointment AS
SELECT office.observation_id AS former, link.claim_observation_id AS appointment, link.subject_id AS anchor
FROM ingestion.position_observation signed
CROSS JOIN LATERAL (
    SELECT claim_observation_id,decision_observation_id,subject_id FROM read_model.mandate_identity
    WHERE claim_observation_id = signed.observation_id OFFSET 0
) link
JOIN ingestion.position_observation office ON office.observation_id = link.decision_observation_id
WHERE signed.mandate_basis = 'Appointment' AND office.position_kind = 'ministerial_cabinet' AND office.temporal_status = 'ended';

-- Restored acts have a signed nominal decision instead of a second position.
-- Read the active, attested pair with its original publication and veto checks.
DO $archive$
BEGIN
    IF to_regclass('read_model.nominal_identity_link_evidence') IS NULL THEN
        RETURN;
    END IF;
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.professional_appointment AS
        SELECT * FROM (%s) current_mandates
        UNION ALL
        SELECT k.claim_observation_id, k.decision_observation_id, k.claimant_id
        FROM knowledge.identity_candidate k
        JOIN knowledge.identity_publication_link pl ON (pl.canonical_id,pl.alias_id,pl.method) =
            (k.claimant_id,k.subject_id,k.method)
        JOIN ingestion.position_observation office ON office.observation_id = k.claim_observation_id
        JOIN ingestion.nominal_decision_observation decision ON decision.observation_id = k.decision_observation_id
        CROSS JOIN LATERAL (
            SELECT 1 FROM read_model.nominal_identity_link_evidence e
            WHERE (e.canonical_id,e.alias_id,e.claim_observation_id,e.decision_observation_id) =
                (k.claimant_id,k.subject_id,k.claim_observation_id,k.decision_observation_id)
            LIMIT 1
        ) admitted
        WHERE k.method = 'nominal_document' AND k.state = 'confirmed'
          AND office.position_kind = 'ministerial_cabinet' AND office.temporal_status = 'ended'
          AND decision.decision_kind = 'nomination' AND decision.cabinet_issuer IS NOT NULL
          AND NOT read_model.identity_link_excluded(k.claimant_id, k.subject_id)
    $view$, rtrim(pg_get_viewdef('knowledge.professional_appointment'::regclass), E'; \n'));
END;
$archive$;

CREATE VIEW knowledge.professional_publication_lead AS
WITH plans AS MATERIALIZED (
    SELECT DISTINCT plan.observation_id AS plan, holder.entity_id AS anchor, holder.observation_id AS actor, office.observation_id AS former,
           link.appointment, applicant.given_name, applicant.family_name, holder.normalized_name, company.normalized_name AS employer,
           company.observation_id AS plan_org, company.display_name AS planned_name, opinion.observed_on AS after_on
    FROM knowledge.professional_appointment link
    JOIN ingestion.position_observation office ON office.observation_id = link.former
    JOIN read_model.projected_identity holder ON holder.entity_id = link.anchor
    JOIN ingestion.person_observation applicant ON applicant.observation_id = holder.observation_id
    JOIN ingestion.position_observation plan ON (plan.batch_id, plan.person_key) = (office.batch_id, office.person_key)
    JOIN ingestion.organization_observation company ON (company.batch_id, company.source_entity_id) = (plan.batch_id, plan.organization_key)
    JOIN ingestion.observation opinion ON opinion.id = plan.observation_id
    WHERE office.effective_to <= opinion.observed_on AND NOT office.temporal_conflict
      AND plan.position_kind = 'professional_affiliation' AND plan.temporal_status = 'planned' AND NOT plan.temporal_conflict
      AND opinion.assertion_kind IN ('official_record','assertion')
      AND plan.effective_from IS NULL AND plan.effective_to IS NULL
      AND company.organization_kind = 'documented_organization' AND company.sector IN ('unknown','private')
      AND btrim(applicant.given_name) <> '' AND btrim(applicant.family_name) <> ''
      AND knowledge.career_lead_current(plan.observation_id) AND knowledge.career_lead_current(company.observation_id)
      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = office.observation_id OFFSET 0)
      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = holder.observation_id OFFSET 0)
), matches AS MATERIALIZED (
    SELECT p.*, registry.observation_id AS registry_role, employer.entity_id AS employer_id, employer.observation_id AS registry_org,
           registered.entity_id AS representative, registered.observation_id AS representative_proof, org.display_name AS employer_name,
           org.normalized_name AS registered_label,org.display_name AS registered_name, org.usage_name, CASE WHEN cardinality(proof.document_references) = 1 THEN proof.document_references[1] END AS website_origin,
           registry.document_id, job.position_kind
    FROM plans p
    JOIN read_model.projected_identity registered ON registered.normalized_name = p.normalized_name AND registered.kind = 'person'
    JOIN ingestion.person_observation named ON named.observation_id = registered.observation_id
    JOIN read_model.projected_position registry ON registry.person_id = registered.entity_id
    JOIN ingestion.position_observation job ON job.observation_id = registry.observation_id
    JOIN read_model.projected_identity employer ON employer.entity_id = registry.organization_id
    JOIN ingestion.organization_observation org ON org.observation_id = employer.observation_id
    CROSS JOIN LATERAL (SELECT document_references FROM ingestion.public_observation WHERE id = employer.observation_id OFFSET 0) proof
    CROSS JOIN LATERAL (SELECT assertion_kind FROM ingestion.public_observation WHERE id = job.observation_id OFFSET 0) role
    WHERE org.organization_kind = 'registered_interest_organization' AND job.position_kind IN ('lobbying_representative','registered_management')
      AND role.assertion_kind = 'declaration' AND NOT job.temporal_conflict
      AND (lower(btrim(named.given_name)),lower(btrim(named.family_name))) = (lower(btrim(p.given_name)),lower(btrim(p.family_name)))
      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = registered.observation_id OFFSET 0)
      AND ((org.normalized_name = p.employer AND read_model.mobility_employer_terminal_plus_matches(p.planned_name,org.display_name))
           OR (org.usage_name IS NOT NULL AND knowledge.employer_key(org.usage_name) = knowledge.employer_key(p.planned_name)
               AND read_model.mobility_employer_terminal_plus_matches(p.planned_name,org.usage_name)))
)
SELECT DISTINCT encode(sha256(convert_to(jsonb_build_array(plan,siren)::text,'UTF8')),'hex') AS request_key,
       unit.siren, employer_name, m.usage_name, website_origin, given_name, family_name, after_on, document_id,
       anchor, actor, appointment, former, plan, plan_org, representative, representative_proof, registry_role, registry_org,
       unit.canonical_observation_id AS legal, ARRAY[plan,plan_org,actor,former,appointment,representative_proof,registry_role,registry_org,unit.canonical_observation_id] AS proofs
FROM matches m
CROSS JOIN LATERAL (
    SELECT canonical_observation_id,siren FROM read_model.lobbying_legal_unit_identity_evidence unit
    WHERE (unit.alias_id,unit.alias_observation_id) = (m.employer_id,m.registry_org) OFFSET 0
) unit
JOIN ingestion.organization_observation legal ON legal.observation_id = unit.canonical_observation_id
WHERE m.position_kind = 'lobbying_representative'
  AND legal.normalized_name = m.registered_label
  AND read_model.mobility_employer_terminal_plus_matches(m.registered_name,legal.display_name)
  AND NOT EXISTS (SELECT FROM matches other WHERE other.plan = m.plan AND other.registry_role <> m.registry_role);

-- Join only the exact person, employer and attestation of the reviewed batch.
-- A match is a witness for the existing career rule, never an employment interval.
CREATE VIEW knowledge.professional_publication_evidence AS
WITH publications AS MATERIALIZED (
    SELECT edition.source, holder.entity_id AS witness, person.observation_id AS witness_proof,
           role.observation_id AS employment, employer.observation_id AS employer,
           lower(btrim(person.given_name)) AS given_name, lower(btrim(person.family_name)) AS family_name,
           employer.display_name, employer.registry_identifiers, r.publisher_id, evidence.observed_on,
           doc.producer, doc.sha256, doc.url
    FROM ingestion.professional_publication_receipt r
    JOIN ingestion.batch edition ON edition.id = r.batch_id
    JOIN ingestion.source_scope accepted ON (accepted.source,accepted.scope,accepted.revision) =
        (edition.source,edition.publication_scope,edition.revision)
    JOIN ingestion.position_observation role ON role.batch_id = edition.id
    JOIN ingestion.person_observation person ON (person.batch_id,person.source_entity_id) = (role.batch_id,role.person_key)
    JOIN ingestion.organization_observation employer ON (employer.batch_id,employer.source_entity_id) = (role.batch_id,role.organization_key)
    JOIN read_model.projected_identity holder ON holder.observation_id = person.observation_id
    CROSS JOIN LATERAL (
        SELECT observed_on,assertion_kind FROM ingestion.public_observation WHERE id = role.observation_id OFFSET 0
    ) evidence
    JOIN ingestion.observation_document linked ON linked.observation_id = role.observation_id AND linked.document_id = r.input_id
    JOIN ingestion.document doc ON doc.id = r.input_id
    WHERE role.position_kind = 'professional_affiliation' AND role.temporal_status IN ('unknown','observed_current')
      AND NOT EXISTS (SELECT FROM ingestion.revised_position WHERE observation_id = role.observation_id)
      AND evidence.assertion_kind = 'declaration' AND NOT role.temporal_conflict
      AND role.effective_from IS NULL AND role.effective_to IS NULL
      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = person.observation_id OFFSET 0)
      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = employer.observation_id OFFSET 0)
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id IN (r.input_id, r.publisher_id) OFFSET 0)
)
SELECT DISTINCT lead.request_key, p.source, lead.anchor, lead.actor, lead.appointment, lead.former,
       lead.legal AS registration, lead.siren, lead.representative, lead.representative_proof,
       lead.registry_role, lead.registry_org, lead.plan, lead.plan_org,
       p.witness, p.witness_proof, p.employment, p.employer
FROM publications p
JOIN knowledge.professional_publication_lead lead
  ON (lower(btrim(lead.given_name)),lower(btrim(lead.family_name))) = (p.given_name,p.family_name)
JOIN ingestion.observation plan ON plan.id = lead.plan
JOIN ingestion.batch plan_batch ON plan_batch.id = plan.batch_id
LEFT JOIN ingestion.observation_document plan_doc ON plan_doc.observation_id = plan.id
JOIN ingestion.document opinion ON opinion.id = coalesce(plan_doc.document_id,plan_batch.document_id)
JOIN ingestion.document registry ON registry.id = lead.document_id
JOIN ingestion.observation appointment ON appointment.id = lead.appointment
JOIN ingestion.batch act_batch ON act_batch.id = appointment.batch_id
LEFT JOIN ingestion.observation_document act_doc ON act_doc.observation_id = appointment.id
JOIN ingestion.document act ON act.id = coalesce(act_doc.document_id,act_batch.document_id)
WHERE EXISTS (SELECT FROM publications)
  AND p.observed_on > lead.after_on AND p.witness NOT IN (lead.representative,lead.anchor)
  AND ((knowledge.employer_key(p.display_name) = knowledge.employer_key(lead.employer_name)
        AND read_model.mobility_employer_terminal_plus_matches(p.display_name,lead.employer_name))
    OR (knowledge.employer_key(p.display_name) = knowledge.employer_key(lead.usage_name)
        AND read_model.mobility_employer_terminal_plus_matches(p.display_name,lead.usage_name)))
  AND p.source NOT IN (opinion.source,registry.source,act.source)
  AND p.producer NOT IN (opinion.producer,registry.producer,act.producer)
  AND p.sha256 NOT IN (opinion.sha256,registry.sha256,act.sha256)
  AND p.url NOT IN (opinion.url,registry.url,act.url)
  AND (p.publisher_id IS NULL OR p.registry_identifiers = ARRAY['siren:' || lead.siren]);

-- Reuse an existing documented career before contacting any publisher.
-- Historical links remain subject to the same visibility and withdrawal checks.
CREATE VIEW knowledge.professional_publication_stock AS
SELECT DISTINCT encode(sha256(convert_to(jsonb_build_array(c.plan,substr(c.reference_id,7))::text,'UTF8')),'hex') AS request_key
FROM knowledge.current_career_support c
WHERE c.plan IS NOT NULL AND c.registrant = c.alias_observation_id
  AND NOT read_model.identity_link_excluded(c.canonical_id,c.alias_id);

DO $stock$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN;
    END IF;
    CREATE OR REPLACE VIEW knowledge.professional_publication_stock AS
    SELECT encode(sha256(convert_to(jsonb_build_array(c.plan,substr(c.reference_id,7))::text,'UTF8')),'hex') AS request_key
    FROM knowledge.current_career_support c
    WHERE c.plan IS NOT NULL AND c.registrant = c.alias_observation_id
      AND NOT read_model.identity_link_excluded(c.canonical_id,c.alias_id)
    UNION
    SELECT encode(sha256(convert_to(jsonb_build_array(m.planned_position_observation_id,(e.proof).siren)::text,'UTF8')),'hex')
    FROM knowledge.lobbying_confirmed_decision_evidence e
    JOIN knowledge.lobbying_mobility_decision_evidence m USING (transition_id)
    JOIN read_model.career_identity ci ON (ci.canonical_id,ci.alias_id) = (e.canonical_id,e.alias_id)
    WHERE m.planned_position_observation_id IS NOT NULL;
END;
$stock$;

-- Keep the existing career reconciliation and transition machinery. These extra
-- witnesses carry precise proof IDs; no search lead is a published witness.
DO $publication$
BEGIN
    EXECUTE format($view$ CREATE OR REPLACE VIEW knowledge.registry_career_input AS
        SELECT previous.* FROM (%s) previous
        UNION
        SELECT anchor, actor, appointment, former, registration, siren, representative, representative_proof,
               registry_role, registry_org, plan, plan_org, witness, witness_proof, employment, employer, NULL::bigint AS branch
        FROM knowledge.professional_publication_evidence
    $view$, rtrim(pg_get_viewdef('knowledge.registry_career_input'::regclass), E'; \n'));
END;
$publication$;

-- A signed appointment can be a structured position or an admitted
-- nominal decision. Both can arrive after the planned job and the registry.
CREATE OR REPLACE FUNCTION knowledge.reconcile_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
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
        UNION ALL
        SELECT FROM ingestion.nominal_decision_observation WHERE batch_id = ANY(changed_batches)
            AND decision_kind = 'nomination' AND cabinet_issuer IS NOT NULL
    ) THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF NOT EXISTS (SELECT FROM knowledge.identity_candidate WHERE method = rule AND state <> 'superseded')
       AND NOT EXISTS (SELECT FROM knowledge.identity_candidate
                       WHERE method IN ('dated_mandate', 'nominal_document') AND state = 'confirmed') THEN RETURN; END IF;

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

-- Archived nominal appointments have no snapshot publication flag.
-- They must still pass their own full proof and veto check on every read.
CREATE OR REPLACE FUNCTION knowledge.career_support_current(p knowledge.registry_career_input)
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
          WHERE current.id = piece.id AND published.visible OFFSET 0)
          AND NOT (piece.id = p.appointment AND EXISTS (
              SELECT FROM knowledge.professional_appointment a
              WHERE (a.former,a.appointment,a.anchor) = (p.former,p.appointment,p.anchor)
                AND EXISTS (SELECT FROM ingestion.nominal_decision_observation WHERE observation_id = a.appointment)
              OFFSET 0)))
  AND NOT EXISTS (SELECT FROM ingestion.revised_position WHERE observation_id = p.employment)
  AND (p.plan IS NULL OR (knowledge.career_lead_current(p.plan)
       AND knowledge.career_lead_current(p.plan_org)))
  AND EXISTS (
      SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS unit
      WHERE (unit.canonical_observation_id, unit.alias_observation_id) =
            (p.registration, p.registry_org));
$$;

-- Describe the nature of the attached proof independently of the publisher's name.
CREATE OR REPLACE FUNCTION read_model.career_proof_pieces(canonical uuid, alias uuid)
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
    LEFT JOIN ingestion.professional_publication_receipt receipt ON receipt.batch_id = employer.batch_id
    LEFT JOIN ingestion.observation_document job ON job.observation_id = c.employment
    LEFT JOIN ingestion.observation_document company ON company.observation_id = c.employer
    LEFT JOIN ingestion.organization_observation organization ON organization.observation_id = c.employer
    JOIN ingestion.observation AS proof ON proof.id = c.employment
    LEFT JOIN knowledge.career_act AS act ON act.observation_id = c.appointment
    CROSS JOIN LATERAL (
        SELECT CASE WHEN receipt.publisher_id IS NOT NULL OR
                         (proof.assertion_kind = 'declaration' AND job.document_id <> company.document_id
                           AND organization.registry_identifiers = ARRAY[c.reference_id]) THEN 'cabinet_employer'
                    WHEN (receipt.batch_id IS NOT NULL OR employer.affiliation_identity_role = 'mention')
                        AND proof.assertion_kind = 'declaration'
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

-- The restored and new supports may corroborate the exact same link.
-- Its proof pieces still include every independent observation.
DO $distinct_links$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NOT NULL THEN
        EXECUTE format('CREATE OR REPLACE VIEW read_model.career_identity AS SELECT DISTINCT * FROM (%s) links',
            rtrim(pg_get_viewdef('read_model.career_identity'::regclass), E'; \n'));
    END IF;
END;
$distinct_links$;
