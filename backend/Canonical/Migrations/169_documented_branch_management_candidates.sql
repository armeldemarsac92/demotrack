-- Share the signed cabinet and current restricted intent checks with both roster rules.
CREATE FUNCTION knowledge.lobbying_mobility_opinions(canonical uuid DEFAULT NULL)
RETURNS TABLE (
    canonical_id uuid, canonical_proof bigint, normalized_name text, given_name text, family_name text,
    former_proof bigint, cabinet_end date, appointment_proof bigint, opinion_date date,
    planned_role bigint, plan_key text, planned_company bigint, company_name text, proposed_title text
)
LANGUAGE sql STABLE SET jit = off AS $$
    SELECT claimant.entity_id AS canonical_id, claimant.observation_id AS canonical_proof,
           claimant.normalized_name, btrim(applicant.given_name) AS given_name,
           btrim(applicant.family_name) AS family_name, former.observation_id AS former_proof,
           former.effective_to AS cabinet_end, decision.observation_id AS appointment_proof,
           claim.observed_on AS opinion_date, planned.observation_id AS planned_role,
           proposal.external_id AS plan_key, company.observation_id AS planned_company, company.normalized_name AS company_name,
           knowledge.mobility_title_key(planned.normalized_title) AS proposed_title
    FROM read_model.projected_position AS assignment
    JOIN ingestion.position_observation AS former ON former.observation_id = assignment.observation_id
    JOIN ingestion.public_observation_by_id(former.observation_id) AS claim ON (claim.id, claim.batch_id) = (former.observation_id, former.batch_id)
        AND claim.assertion_kind = 'official_record'
    JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
        (former.batch_id, assignment.source, assignment.revision, assignment.document_id)
    JOIN ingestion.document AS notice ON notice.id = batch.document_id
    JOIN read_model.projected_identity AS claimant ON claimant.entity_id = assignment.person_id
        AND (claimant.source, claimant.revision, claimant.document_id) = (batch.source, batch.revision, batch.document_id)
        AND claimant.kind = 'person'
    JOIN ingestion.person_observation AS applicant ON (applicant.observation_id, applicant.batch_id, applicant.source_entity_id) =
        (claimant.observation_id, batch.id, former.person_key)
    JOIN ingestion.public_observation_by_id(applicant.observation_id) AS named ON (named.id, named.batch_id, named.observed_on) =
        (applicant.observation_id, batch.id, claim.observed_on) AND named.assertion_kind = 'official_record'
    JOIN LATERAL (
        SELECT link.* FROM read_model.nominal_identity_link_evidence AS link
        WHERE (link.claim_observation_id, link.canonical_id) = (former.observation_id, claimant.entity_id)
        OFFSET 0
    ) AS nominal ON true
    JOIN LATERAL (
        SELECT act.* FROM read_model.nominal_decision AS act
        WHERE (act.observation_id, act.subject_id) = (nominal.decision_observation_id, nominal.alias_id)
          AND act.source = 'jorf' AND act.decision_kind = 'nomination' AND act.normalized_name = claimant.normalized_name
        OFFSET 0
    ) AS decision ON true
    JOIN ingestion.public_observation_by_id(decision.observation_id) AS act ON act.assertion_kind = 'official_decision'
    JOIN LATERAL (
        SELECT proof.* FROM read_model.identity_document_proof AS proof
        WHERE proof.entity_id = decision.subject_id AND proof.source = decision.source
          AND proof.normalized_name = claimant.normalized_name
        OFFSET 0
    ) AS appointee ON true
    JOIN ingestion.observation AS proposal ON proposal.batch_id = batch.id AND proposal.kind = 'position'
        AND proposal.visibility = 'restricted'
    JOIN ingestion.position_observation AS planned ON planned.observation_id = proposal.id
        AND planned.person_key = former.person_key AND planned.temporal_status = 'planned'
    JOIN ingestion.organization_observation AS company ON (company.batch_id, company.source_entity_id) =
        (batch.id, planned.organization_key)
    WHERE assignment.source = 'hatvp-mobility-opinions'
      AND ($1 IS NULL OR claimant.entity_id = $1)
      AND notice.url ~ '^https://www\.hatvp\.fr/wordpress/wp-content/uploads/[^?#]+\.[pP][dD][fF]$'
      AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended' AND NOT former.temporal_conflict
      AND former.effective_from < former.effective_to AND former.effective_to <= claim.observed_on
      AND decision.published_on <= claim.observed_on AND decision.article_id ~ '^JORFARTI[0-9]{12}$'
      AND read_model.search_identity_is_current(appointee.entity_id)
      AND read_model.cabinet_appointment_anchor(appointee.entity_id) = claimant.entity_id
      AND EXISTS (
          SELECT FROM read_model.cabinet_appointment_issuer AS issuer WHERE issuer.observation_id = decision.observation_id
      )
      AND btrim(applicant.given_name) <> '' AND btrim(applicant.family_name) <> ''
      AND knowledge.lobbying_recent_mobility_intent_is_current(
          former.observation_id, planned.observation_id, company.observation_id);
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_mobility_leads()
RETURNS TABLE (
    canonical_id uuid, canonical_proof bigint, normalized_name text, given_name text, family_name text,
    former_proof bigint, cabinet_end date, appointment_proof bigint, opinion_date date,
    planned_role bigint, plan_key text, planned_company bigint, company_name text, proposed_title text,
    registry_person uuid, registry_person_proof bigint, registry_organization uuid, registry_organization_proof bigint,
    registry_position_proof bigint, siren text, employer_name text, registry_title text, website_origin text,
    registry_document_id bigint, legal_organization_observation_id bigint
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH opinions AS MATERIALIZED (
        SELECT * FROM knowledge.lobbying_mobility_opinions()
    ), matched AS MATERIALIZED (
        SELECT opinion.*, person.entity_id AS registry_person, person.observation_id AS registry_person_proof,
               organization.entity_id AS registry_organization, organization.observation_id AS registry_organization_proof,
               position.observation_id AS registry_position_proof, substring(declaration.registry_identifiers[1] FROM 7) AS siren,
               organization.display_name AS employer_name, knowledge.mobility_title_key(role.normalized_title) AS registry_title,
               CASE WHEN cardinality(registrant.document_references) = 1
                    THEN registrant.document_references[1] END AS website_origin, batch.document_id AS registry_document_id
        FROM opinions AS opinion
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying' AND organization.kind = 'organization'
            AND organization.normalized_name = opinion.company_name
        JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = organization.observation_id
            AND declaration.source_entity_id = organization.source_entity_id
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (declaration.batch_id, organization.source, organization.revision, organization.document_id)
        JOIN ingestion.document AS export ON export.id = batch.document_id
        JOIN read_model.projected_position AS position ON position.organization_id = organization.entity_id
            AND (position.source, position.revision, position.document_id) = (batch.source, batch.revision, batch.document_id)
        JOIN ingestion.position_observation AS role ON (role.observation_id, role.batch_id, role.organization_key) =
            (position.observation_id, batch.id, declaration.source_entity_id)
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id AND person.kind = 'person'
            AND (person.source, person.revision, person.document_id) = (batch.source, batch.revision, batch.document_id)
            AND person.normalized_name = opinion.normalized_name AND person.source_entity_id = role.person_key
        JOIN ingestion.person_observation AS name ON (name.observation_id, name.batch_id) = (person.observation_id, batch.id)
            AND lower(btrim(name.given_name)) = lower(opinion.given_name) AND lower(btrim(name.family_name)) = lower(opinion.family_name)
        JOIN ingestion.public_observation_by_id(role.observation_id) AS represented ON (represented.id, represented.batch_id) = (role.observation_id, batch.id)
            AND represented.assertion_kind = 'declaration' AND represented.locator ~ '\.collaborateurs\[[0-9]+\]$'
        JOIN ingestion.public_observation_by_id(person.observation_id) AS named ON (named.id, named.batch_id, named.source_record_id, named.locator) =
            (person.observation_id, batch.id, represented.source_record_id, represented.locator) AND named.assertion_kind = 'declaration'
        JOIN ingestion.public_observation_by_id(declaration.observation_id) AS registrant ON (registrant.id, registrant.batch_id, registrant.source_record_id) =
            (declaration.observation_id, batch.id, declaration.source_entity_id) AND registrant.assertion_kind = 'declaration'
        WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
          AND read_model.source_edition_is_current(batch.source, batch.revision)
          AND export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND declaration.organization_kind = 'registered_interest_organization' AND declaration.invalid_siret IS NOT TRUE
          AND cardinality(declaration.registry_identifiers) = 1 AND declaration.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
          AND declaration.source_entity_id = 'lobbying:org:SIREN:' || substring(declaration.registry_identifiers[1] FROM 7)
          AND role.position_kind = 'lobbying_representative'
          AND registrant.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND regexp_replace(represented.locator, '\.collaborateurs\[[0-9]+\]$', '') = registrant.locator
    ), unambiguous_registry AS (
        SELECT canonical_id, planned_role
        FROM matched
        GROUP BY canonical_id, planned_role
        HAVING count(DISTINCT registry_organization) = 1 AND count(DISTINCT registry_position_proof) = 1
    )
    SELECT match.*, legal.canonical_observation_id
    FROM matched AS match
    JOIN unambiguous_registry AS identified USING (canonical_id, planned_role)
    LEFT JOIN LATERAL (
        SELECT evidence.canonical_observation_id
        FROM read_model.lobbying_legal_unit_identity_evidence AS evidence
        JOIN ingestion.organization_observation AS official ON official.observation_id = evidence.canonical_observation_id
            AND official.normalized_name = match.company_name
        WHERE (evidence.alias_id, evidence.alias_observation_id, evidence.siren) =
            (match.registry_organization, match.registry_organization_proof, match.siren)
    ) AS legal ON true;
$$;

CREATE VIEW knowledge.dated_official_affiliation AS
SELECT proof.observation_id, proof.person_id, proof.person_observation_id, proof.organization_observation_id,
       proof.source, proof.document_sha256, proof.person_name, proof.organization_name, proof.normalized_title,
       date.attested_on, role.position_kind, role.affiliation_hearing_on
FROM knowledge.official_public_position_proof AS proof
JOIN ingestion.position_observation AS role ON role.observation_id = proof.observation_id
JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
JOIN ingestion.observation AS title ON title.id = proof.observation_id
JOIN ingestion.observation AS named ON named.id = proof.person_observation_id
JOIN ingestion.observation AS employer ON employer.id = proof.organization_observation_id
LEFT JOIN ingestion.observation_document AS linked_title ON linked_title.observation_id = title.id
LEFT JOIN ingestion.observation_document AS linked_name ON linked_name.observation_id = named.id
LEFT JOIN ingestion.observation_document AS linked_employer ON linked_employer.observation_id = employer.id
JOIN ingestion.document AS document ON document.id = coalesce(linked_title.document_id, batch.document_id)
    AND document.id = coalesce(linked_name.document_id, batch.document_id)
    AND document.id = coalesce(linked_employer.document_id, batch.document_id)
CROSS JOIN LATERAL (
    SELECT CASE
        WHEN role.affiliation_hearing_on IS NOT NULL THEN
            CASE WHEN role.affiliation_hearing_on <= proof.observed_on THEN role.affiliation_hearing_on END
        WHEN role.source_published_on = document.published_on AND proof.observed_on = document.published_on THEN
            document.published_on
    END AS attested_on
) AS date
WHERE proof.affiliation_identity_role = 'mention' AND proof.publication_scope <> ''
  AND document.external_id = proof.publication_scope
  AND role.position_kind IN ('institutional_relations', 'professional_affiliation')
  AND role.temporal_status = 'unknown' AND NOT role.temporal_conflict
  AND role.effective_from IS NULL AND role.effective_to IS NULL
  AND (title.source_record_id, named.source_record_id, employer.source_record_id) =
      (proof.publication_scope, proof.publication_scope, proof.publication_scope)
  AND named.assertion_kind = 'official_record' AND employer.assertion_kind = 'official_record'
  AND named.observed_on = proof.observed_on AND employer.observed_on = proof.observed_on
  AND date.attested_on IS NOT NULL;

CREATE OR REPLACE VIEW knowledge.dated_institutional_affiliation AS
SELECT observation_id, person_id, person_observation_id, organization_observation_id,
       source, document_sha256, person_name, organization_name, normalized_title, attested_on
FROM knowledge.dated_official_affiliation
WHERE position_kind = 'institutional_relations';

CREATE FUNCTION knowledge.branch_management_title_matches(title text, core_title text, branch_name text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT $1 = $2 || ' ' || $3
        OR $1 = $2 || ' de ' || $3
        OR $1 = $2 || ' de l ' || $3
        OR $1 = $2 || ' de la ' || $3
        OR $1 = $2 || ' du ' || $3
        OR $1 = $2 || ' des ' || $3;
$$;

CREATE FUNCTION knowledge.lobbying_branch_management_candidates(canonical uuid DEFAULT NULL, alias uuid DEFAULT NULL)
RETURNS TABLE (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH branches AS MATERIALIZED (
        SELECT DISTINCT ON (opinion.canonical_id, opinion.planned_role, relation.observation_id)
               opinion.*, relation.observation_id AS branch_relationship, branch.normalized_name AS branch_name,
               scope.core_title, left(branch.normalized_name, -length(scope.acronym) - 1) AS branch_name_without_acronym,
               batch.source AS opinion_source, notice.sha256 AS opinion_document
        FROM knowledge.lobbying_mobility_opinions($1) AS opinion
        JOIN ingestion.position_observation AS plan ON plan.observation_id = opinion.planned_role
        JOIN ingestion.organization_observation AS company ON company.observation_id = opinion.planned_company
            AND company.original_type = 'association'
        JOIN ingestion.batch AS batch ON batch.id = plan.batch_id
        LEFT JOIN ingestion.observation_document AS linked_plan ON linked_plan.observation_id = plan.observation_id
        JOIN ingestion.document AS notice ON notice.id = coalesce(linked_plan.document_id, batch.document_id)
        JOIN ingestion.relationship_observation AS relation ON relation.batch_id = batch.id
            AND relation.relationship_type = 'PART_OF'
        JOIN ingestion.organization_observation AS parent ON (parent.batch_id, parent.source_entity_id) =
            (batch.id, relation.object_key)
            AND parent.organization_kind = 'documented_organization' AND parent.original_type = 'association'
            AND parent.normalized_name = opinion.company_name
        JOIN ingestion.organization_observation AS branch ON (branch.batch_id, branch.source_entity_id) =
            (batch.id, relation.subject_key)
            AND branch.organization_kind = 'documented_organization' AND branch.original_type = 'branche'
            AND branch.normalized_name <> parent.normalized_name
        CROSS JOIN LATERAL (
            SELECT lower(substring(branch.display_name FROM ' \(([A-Z][A-Z0-9]{1,11})\)$')) AS acronym,
                   substring(opinion.proposed_title FROM '^(directeur general|directrice generale) ') AS core_title
        ) AS scope
        JOIN ingestion.public_observation_by_id(relation.observation_id) AS relationship_proof
            ON (relationship_proof.batch_id, relationship_proof.source_record_id, relationship_proof.observed_on) =
               (batch.id, batch.publication_scope, opinion.opinion_date)
            AND relationship_proof.assertion_kind = 'official_record'
        JOIN ingestion.public_observation_by_id(branch.observation_id) AS branch_proof
            ON (branch_proof.batch_id, branch_proof.source_record_id, branch_proof.observed_on, branch_proof.locator) =
               (batch.id, batch.publication_scope, opinion.opinion_date, relationship_proof.locator)
            AND branch_proof.assertion_kind = 'official_record'
        JOIN ingestion.public_observation_by_id(parent.observation_id) AS parent_proof
            ON (parent_proof.batch_id, parent_proof.source_record_id, parent_proof.observed_on, parent_proof.locator) =
               (batch.id, batch.publication_scope, opinion.opinion_date, relationship_proof.locator)
            AND parent_proof.assertion_kind = 'official_record'
        LEFT JOIN ingestion.observation_document AS linked_relation ON linked_relation.observation_id = relation.observation_id
        LEFT JOIN ingestion.observation_document AS linked_branch ON linked_branch.observation_id = branch.observation_id
        LEFT JOIN ingestion.observation_document AS linked_parent ON linked_parent.observation_id = parent.observation_id
        WHERE (coalesce(linked_relation.document_id, batch.document_id),
               coalesce(linked_branch.document_id, batch.document_id),
               coalesce(linked_parent.document_id, batch.document_id)) = (notice.id, notice.id, notice.id)
          AND right(branch.normalized_name, length(scope.acronym) + 1) = ' ' || scope.acronym
          AND knowledge.branch_management_title_matches(opinion.proposed_title, scope.core_title, branch.normalized_name)
        ORDER BY opinion.canonical_id, opinion.planned_role, relation.observation_id,
                 opinion.cabinet_end DESC, opinion.former_proof, opinion.appointment_proof
    ), roster AS MATERIALIZED (
        SELECT branch.*, person.entity_id AS registry_person, person.observation_id AS registry_person_proof,
               organization.entity_id AS registry_organization, declaration.observation_id AS registry_organization_proof,
               role.observation_id AS registry_position_proof, substr(declaration.registry_identifiers[1], 7) AS siren,
               export.sha256 AS registry_document
        FROM branches AS branch
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying' AND organization.kind = 'organization'
            AND organization.normalized_name = branch.company_name
        JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = organization.observation_id
            AND declaration.source_entity_id = organization.source_entity_id
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (declaration.batch_id, organization.source, organization.revision, organization.document_id)
        JOIN ingestion.document AS export ON export.id = batch.document_id
        JOIN read_model.projected_position AS position ON position.organization_id = organization.entity_id
            AND (position.source, position.revision, position.document_id) = (batch.source, batch.revision, batch.document_id)
        JOIN ingestion.position_observation AS role ON (role.observation_id, role.batch_id, role.organization_key) =
            (position.observation_id, batch.id, declaration.source_entity_id)
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id AND person.kind = 'person'
            AND (person.source, person.revision, person.document_id) = (batch.source, batch.revision, batch.document_id)
            AND person.normalized_name = branch.normalized_name AND person.source_entity_id = role.person_key
        JOIN ingestion.person_observation AS name ON (name.observation_id, name.batch_id, name.source_entity_id) =
            (person.observation_id, batch.id, role.person_key)
            AND lower(btrim(name.given_name)) = lower(branch.given_name)
            AND lower(btrim(name.family_name)) = lower(branch.family_name)
        JOIN ingestion.public_observation_by_id(role.observation_id) AS manager
            ON (manager.batch_id, manager.source_record_id) = (batch.id, role.person_key)
            AND manager.assertion_kind = 'declaration'
        JOIN ingestion.public_observation_by_id(name.observation_id) AS named
            ON (named.batch_id, named.source_record_id, named.locator) = (batch.id, manager.source_record_id, manager.locator)
            AND named.assertion_kind = 'declaration'
        JOIN ingestion.public_observation_by_id(declaration.observation_id) AS registrant
            ON (registrant.batch_id, registrant.source_record_id) = (batch.id, declaration.source_entity_id)
            AND registrant.assertion_kind = 'declaration'
        LEFT JOIN ingestion.observation_document AS linked_manager ON linked_manager.observation_id = role.observation_id
        LEFT JOIN ingestion.observation_document AS linked_name ON linked_name.observation_id = name.observation_id
        LEFT JOIN ingestion.observation_document AS linked_registrant ON linked_registrant.observation_id = declaration.observation_id
        WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
          AND read_model.source_edition_is_current(batch.source, batch.revision)
          AND export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND (coalesce(linked_manager.document_id, batch.document_id),
               coalesce(linked_name.document_id, batch.document_id),
               coalesce(linked_registrant.document_id, batch.document_id)) = (export.id, export.id, export.id)
          AND declaration.organization_kind = 'registered_interest_organization' AND declaration.invalid_siret IS NOT TRUE
          AND declaration.registry_identifiers[1] ~ '^siren:' AND cardinality(declaration.registry_identifiers) = 1
          AND ingestion.is_valid_siren(substr(declaration.registry_identifiers[1], 7))
          AND declaration.source_entity_id = 'lobbying:org:SIREN:' || substr(declaration.registry_identifiers[1], 7)
          AND role.position_kind = 'registered_management' AND role.temporal_status IN ('unknown', 'observed_current')
          AND NOT role.temporal_conflict AND role.effective_to IS NULL
          AND registrant.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND starts_with(manager.locator, registrant.locator)
          AND substr(manager.locator, length(registrant.locator) + 1) ~ '^\.dirigeants\[[0-9]+\]$'
          AND (knowledge.branch_management_title_matches(role.normalized_title, branch.core_title, branch.branch_name)
            OR knowledge.branch_management_title_matches(role.normalized_title, branch.core_title, branch.branch_name_without_acronym))
          AND NOT read_model.documentary_exclusion_applies(branch.canonical_id, person.entity_id, '{}')
    ), unique_roster AS (
        SELECT canonical_id, planned_role
        FROM roster
        GROUP BY canonical_id, planned_role
        HAVING count(DISTINCT branch_relationship) = 1 AND count(DISTINCT registry_organization) = 1
           AND count(DISTINCT registry_position_proof) = 1
    ), reports AS MATERIALIZED (
        SELECT DISTINCT ON (lead.canonical_id, lead.planned_role, lead.registry_position_proof, report.person_id)
               lead.*, report.person_id AS report_person, report.person_observation_id AS report_person_proof,
               report.organization_observation_id AS report_organization_proof, report.observation_id AS report_position_proof,
               report.attested_on
        FROM roster AS lead
        JOIN unique_roster USING (canonical_id, planned_role)
        JOIN knowledge.dated_official_affiliation AS report ON
            (report.person_name, report.organization_name, report.normalized_title) =
            (lead.normalized_name, lead.branch_name, lead.core_title)
        WHERE report.position_kind = 'professional_affiliation'
          AND report.affiliation_hearing_on IS NOT NULL
          AND report.attested_on > greatest(lead.opinion_date, lead.cabinet_end)
          AND report.source NOT IN (lead.opinion_source, 'lobbying')
          AND report.document_sha256 NOT IN (lead.opinion_document, lead.registry_document)
          AND NOT read_model.documentary_exclusion_applies(lead.canonical_id, report.person_id, '{}')
        ORDER BY lead.canonical_id, lead.planned_role, lead.registry_position_proof, report.person_id,
                 report.attested_on, report.person_observation_id, report.observation_id
    ), ranked_reports AS (
        SELECT report.*, row_number() OVER (
            PARTITION BY report.canonical_id, report.planned_role, report.registry_position_proof
            ORDER BY report.attested_on, report.report_person_proof, report.report_position_proof
        ) AS report_rank
        FROM reports AS report
    )
    SELECT ROW(match.canonical_id, endpoint.entity_id, match.siren, match.canonical_proof, endpoint.person_proof,
               match.report_organization_proof, match.registry_organization_proof, match.report_position_proof,
               match.registry_position_proof, match.former_proof, match.report_person_proof, NULL::bigint,
               'registered_management'::text, match.appointment_proof)::knowledge.lobbying_documented_identity_link,
           match.planned_role, match.planned_company, legal.canonical_observation_id, match.branch_relationship
    FROM ranked_reports AS match
    CROSS JOIN LATERAL (
        SELECT match.report_person, match.report_person_proof
        UNION ALL
        SELECT match.registry_person, match.registry_person_proof WHERE match.report_rank = 1
    ) AS endpoint(entity_id, person_proof)
    LEFT JOIN LATERAL (
        SELECT evidence.canonical_observation_id, official.normalized_name
        FROM read_model.lobbying_legal_unit_identity_evidence AS evidence
        JOIN ingestion.organization_observation AS official ON official.observation_id = evidence.canonical_observation_id
        WHERE (evidence.alias_id, evidence.alias_observation_id, evidence.siren) =
            (match.registry_organization, match.registry_organization_proof, match.siren)
    ) AS legal ON true
    WHERE ($2 IS NULL OR endpoint.entity_id = $2)
      AND (legal.canonical_observation_id IS NULL OR legal.normalized_name = match.company_name);
$$;
