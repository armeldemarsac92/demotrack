CREATE OR REPLACE VIEW knowledge.registry_career_input AS
WITH offices AS MATERIALIZED (
    SELECT link.claim_observation_id AS appointment, office.observation_id AS former,
           holder.entity_id AS anchor, holder.observation_id AS actor, holder.normalized_name AS holder, applicant.normalized_name_parts AS parts,
           office.effective_to AS ended, role.observation_id AS intent, business.observation_id AS firm,
           opinion.observed_on AS issued, role.normalized_title AS title, business.normalized_name AS label, business.display_name AS printed,
           mandate.source, mandate.producer, mandate.sha256, mandate.url, role.temporal_status AS status
    FROM ingestion.position_observation AS office
    -- Resolve only the decision for this office before checking its proofs.
    CROSS JOIN LATERAL (
        SELECT claim_observation_id, subject_id FROM read_model.mandate_identity
        WHERE decision_observation_id = office.observation_id OFFSET 0
    ) AS link
    JOIN knowledge.mandate_input AS mandate ON mandate.observation_id = link.claim_observation_id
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
