-- Serialize the new request rules with documentary reconciliation.
SELECT pg_advisory_xact_lock(501794120947239668);

CREATE TYPE knowledge.lobbying_branch_management_lead AS (
    canonical_id uuid, canonical_proof bigint, normalized_name text, given_name text, family_name text,
    former_proof bigint, cabinet_end date, appointment_proof bigint, opinion_date date,
    planned_role bigint, planned_company bigint, company_name text,
    branch_relationship bigint, branch_name text, branch_organization_proof bigint, parent_organization_proof bigint,
    core_title text, opinion_source text, opinion_document text,
    registry_person uuid, registry_person_proof bigint, registry_organization uuid, registry_organization_proof bigint,
    registry_position_proof bigint, siren text, registry_document text, registry_document_id bigint
);

CREATE FUNCTION knowledge.lobbying_branch_management_leads(canonical uuid DEFAULT NULL, employer_siren text DEFAULT NULL)
RETURNS SETOF knowledge.lobbying_branch_management_lead
LANGUAGE sql STABLE SET jit = off AS $$
    WITH applicants AS MATERIALIZED (
        SELECT $1 AS id WHERE $2 IS NULL
        UNION ALL
        SELECT DISTINCT applicant.entity_id
        FROM knowledge.identity AS registrant
        JOIN read_model.projected_identity AS registration ON registration.entity_id = registrant.id
        JOIN read_model.projected_identity AS applicant ON applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision, batch.document_id) =
            (applicant.source, applicant.revision, applicant.document_id)
        JOIN ingestion.organization_observation AS parent ON parent.batch_id = batch.id
            AND parent.normalized_name = registration.normalized_name
            AND parent.organization_kind = 'documented_organization' AND parent.original_type = 'association'
        WHERE (registrant.source, registrant.kind, registrant.source_entity_id) =
              ('lobbying', 'organization', 'lobbying:org:SIREN:' || $2)
          AND ($1 IS NULL OR applicant.entity_id = $1)
    ), branches AS MATERIALIZED (
        SELECT DISTINCT ON (opinion.canonical_id, opinion.planned_role, relation.observation_id)
               opinion.*, relation.observation_id AS branch_relationship, branch.normalized_name AS branch_name,
               branch.observation_id AS branch_organization_proof, parent.observation_id AS parent_organization_proof,
               scope.core_title, left(branch.normalized_name, -length(scope.acronym) - 1) AS branch_name_without_acronym,
               batch.source AS opinion_source, notice.sha256 AS opinion_document
        FROM applicants AS applicant
        CROSS JOIN LATERAL knowledge.lobbying_mobility_opinions(applicant.id) AS opinion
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
               export.sha256 AS registry_document, export.id AS registry_document_id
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
    )
    SELECT lead.canonical_id, lead.canonical_proof, lead.normalized_name, lead.given_name, lead.family_name,
           lead.former_proof, lead.cabinet_end, lead.appointment_proof, lead.opinion_date,
           lead.planned_role, lead.planned_company, lead.company_name,
           lead.branch_relationship, lead.branch_name, lead.branch_organization_proof, lead.parent_organization_proof,
           lead.core_title, lead.opinion_source, lead.opinion_document,
           lead.registry_person, lead.registry_person_proof, lead.registry_organization, lead.registry_organization_proof,
           lead.registry_position_proof, lead.siren, lead.registry_document, lead.registry_document_id
    FROM roster AS lead
    JOIN unique_roster USING (canonical_id, planned_role)
    WHERE $2 IS NULL OR lead.siren = $2;
$$;

-- A qualifying hearing satisfies the search while the legal unit is being checked.
CREATE FUNCTION knowledge.lobbying_branch_management_hearings(lead knowledge.lobbying_branch_management_lead)
RETURNS TABLE (report_person uuid, report_person_proof bigint, report_organization_proof bigint,
               report_position_proof bigint, attested_on date)
LANGUAGE sql STABLE AS $$
    SELECT report.person_id, report.person_observation_id, report.organization_observation_id,
           report.observation_id, report.attested_on
    FROM knowledge.dated_official_affiliation AS report
    WHERE (report.person_name, report.organization_name, report.normalized_title) =
          (lead.normalized_name, lead.branch_name, lead.core_title)
      AND report.position_kind = 'professional_affiliation'
      AND report.affiliation_hearing_on IS NOT NULL
      AND report.attested_on > greatest(lead.opinion_date, lead.cabinet_end)
      AND report.source NOT IN (lead.opinion_source, 'lobbying')
      AND report.document_sha256 NOT IN (lead.opinion_document, lead.registry_document)
      AND NOT read_model.documentary_exclusion_applies(lead.canonical_id, report.person_id, '{}');
$$;

CREATE FUNCTION knowledge.lobbying_branch_management_legal_proofs(
    registry_organization uuid, registry_organization_proof bigint, siren text, company_name text)
RETURNS TABLE (observation_id bigint)
LANGUAGE sql STABLE AS $$
    SELECT legal.canonical_observation_id
    FROM (VALUES (true)) AS requested(singleton)
    LEFT JOIN LATERAL (
        SELECT evidence.canonical_observation_id, official.normalized_name
        FROM read_model.lobbying_legal_unit_identity_evidence AS evidence
        JOIN ingestion.organization_observation AS official ON official.observation_id = evidence.canonical_observation_id
        WHERE (evidence.alias_id, evidence.alias_observation_id, evidence.siren) = ($1, $2, $3)
    ) AS legal ON true
    WHERE legal.canonical_observation_id IS NULL OR legal.normalized_name = $4;
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_branch_management_candidates(canonical uuid DEFAULT NULL, alias uuid DEFAULT NULL)
RETURNS TABLE (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH reports AS MATERIALIZED (
        SELECT DISTINCT ON (lead.canonical_id, lead.planned_role, lead.registry_position_proof, report.report_person)
               lead.*, report.*
        FROM knowledge.lobbying_branch_management_leads($1) AS lead
        CROSS JOIN LATERAL knowledge.lobbying_branch_management_hearings(lead) AS report
        ORDER BY lead.canonical_id, lead.planned_role, lead.registry_position_proof, report.report_person,
                 report.attested_on, report.report_person_proof, report.report_position_proof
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
           match.planned_role, match.planned_company, legal.observation_id, match.branch_relationship
    FROM ranked_reports AS match
    CROSS JOIN LATERAL (
        SELECT match.report_person, match.report_person_proof
        UNION ALL
        SELECT match.registry_person, match.registry_person_proof WHERE match.report_rank = 1
    ) AS endpoint(entity_id, person_proof)
    CROSS JOIN LATERAL knowledge.lobbying_branch_management_legal_proofs(
        match.registry_organization, match.registry_organization_proof, match.siren, match.company_name) AS legal
    WHERE $2 IS NULL OR endpoint.entity_id = $2;
$$;

-- Keep collaborator searches on the existing evidence and arbitration rules.
ALTER FUNCTION knowledge.professional_affiliation_search_needs(knowledge.lobbying_documented_candidate[], uuid[])
    RENAME TO collaborator_affiliation_search_needs;

CREATE FUNCTION knowledge.lobbying_branch_affiliation_search_needs(applicants uuid[])
RETURNS SETOF knowledge.professional_affiliation_search_need
LANGUAGE sql STABLE AS $$
    WITH branches AS (
        SELECT * FROM knowledge.lobbying_branch_management_leads() WHERE $1 IS NULL
        UNION ALL
        SELECT lead.*
        FROM (SELECT DISTINCT id FROM unnest($1) AS scope(id) WHERE id IS NOT NULL) AS applicant
        CROSS JOIN LATERAL knowledge.lobbying_branch_management_leads(applicant.id) AS lead
    )
    SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex'),
           -- The company-keyed news provider cannot attest a branch hearing.
           NULL::text, lead.given_name, lead.family_name, lead.branch_name,
           greatest(lead.opinion_date, lead.cabinet_end), lead.registry_document_id,
           ARRAY[lead.canonical_proof, lead.former_proof, lead.appointment_proof, lead.planned_role, lead.planned_company,
                 lead.branch_relationship, lead.branch_organization_proof, lead.parent_organization_proof,
                 lead.registry_person_proof, lead.registry_organization_proof, lead.registry_position_proof]
    FROM branches AS lead
    WHERE EXISTS (
        SELECT FROM knowledge.lobbying_branch_management_legal_proofs(
            lead.registry_organization, lead.registry_organization_proof, lead.siren, lead.company_name)
    ) AND NOT EXISTS (
        SELECT FROM knowledge.lobbying_branch_management_hearings(ROW(lead.*)::knowledge.lobbying_branch_management_lead)
    );
$$;

CREATE FUNCTION knowledge.professional_affiliation_search_needs(
    candidates knowledge.lobbying_documented_candidate[], applicants uuid[])
RETURNS TABLE (
    person_request_key text,
    siren text,
    given_name text,
    family_name text,
    employer_name text,
    after_on date,
    registry_document_id bigint,
    proofs bigint[]
)
LANGUAGE sql STABLE AS $$
    SELECT * FROM knowledge.collaborator_affiliation_search_needs($1, $2)
    UNION ALL
    SELECT * FROM knowledge.lobbying_branch_affiliation_search_needs($2);
$$;

CREATE OR REPLACE VIEW knowledge.professional_affiliation_search_need AS
SELECT need.*
FROM knowledge.professional_affiliation_search_needs(ARRAY(
    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
), NULL) AS need;

CREATE OR REPLACE VIEW knowledge.groupe_sos_affiliation_search_lead AS
SELECT siren AS request_key, given_name, family_name, employer_name, after_on, registry_document_id, proofs
FROM knowledge.professional_affiliation_search_need
WHERE siren IS NOT NULL;

CREATE OR REPLACE FUNCTION knowledge.reconcile_professional_affiliation_search_requests(
    needs knowledge.professional_affiliation_search_need[], person_keys text[], sirens text[])
RETURNS void LANGUAGE sql AS $$
    WITH providers AS (
        SELECT kind, by_person, CASE WHEN by_person THEN $2 ELSE $3 END AS keys
        FROM (VALUES ('senate-affiliation-search', true), ('assemblee-affiliation-search', true), ('groupe-sos-news', false))
            AS provider(kind, by_person)
    ), inputs AS MATERIALIZED (
        SELECT provider.kind, target.request_key, max(need.registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT need.proofs ORDER BY need.proofs)::text, 'UTF8')) AS fingerprint,
               -- Every grouped lead must have a witness in the publication opening this search.
               CASE WHEN bool_and(EXISTS (
                   SELECT FROM ingestion.observation AS witness
                   WHERE witness.id = ANY(need.proofs) AND witness.batch_id = event.import_id
               )) THEN event.event_id END AS admission_event_id
        FROM unnest($1) AS need
        CROSS JOIN providers AS provider
        CROSS JOIN LATERAL (
            VALUES (CASE WHEN provider.by_person THEN need.person_request_key ELSE need.siren END)
        ) AS target(request_key)
        LEFT JOIN knowledge.documentary_request_admission_event() AS event ON true
        WHERE target.request_key IS NOT NULL
          AND (provider.keys IS NULL OR target.request_key = ANY(provider.keys))
        GROUP BY provider.kind, target.request_key, event.event_id
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS existing
            (kind, request_key, input_revision, priority, documentary_input, admission_event_id)
        SELECT kind, request_key, document_id, 90, fingerprint, admission_event_id FROM inputs ORDER BY kind, request_key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET documentary_input = EXCLUDED.documentary_input,
            documentary_generation = existing.documentary_generation + 1,
            admission_event_id = CASE WHEN existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input
                                      THEN EXCLUDED.admission_event_id END,
            input_revision = GREATEST(existing.input_revision, EXCLUDED.input_revision),
            next_attempt_at = CASE WHEN existing.lease_token IS NULL THEN statement_timestamp() ELSE existing.next_attempt_at END,
            attempts = 0,
            outcome = CASE WHEN existing.lease_token IS NULL THEN NULL ELSE existing.outcome END
        WHERE existing.outcome IS DISTINCT FROM 'withdrawn' AND (
            existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR
            (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL)
        )
    )
    UPDATE knowledge.enrichment_request AS existing
    SET documentary_input = NULL,
        documentary_generation = documentary_generation + 1,
        admission_event_id = NULL,
        next_attempt_at = CASE WHEN lease_token IS NULL THEN NULL ELSE next_attempt_at END,
        attempts = 0,
        outcome = CASE WHEN lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
    WHERE existing.kind IN (
        SELECT provider.kind FROM providers AS provider
        WHERE provider.keys IS NULL OR existing.request_key = ANY(provider.keys)
    ) AND existing.documentary_input IS NOT NULL
      AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key));
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[])
RETURNS void LANGUAGE sql VOLATILE AS $$
    WITH request_scope AS MATERIALIZED (
        SELECT * FROM knowledge.lobbying_employer_request_scope()
    ), current_stage AS MATERIALIZED (
        SELECT stage.scoped_applicants, stage.government_request_keys
        FROM knowledge.lobbying_report_projection_state AS stage CROSS JOIN request_scope
        WHERE stage.singleton AND stage.arbitration_initialized AND request_scope.stage_is_current
    ), scoped_stage AS MATERIALIZED (
        SELECT * FROM current_stage WHERE scoped_applicants IS NOT NULL
    ), invalidated AS (
        -- The next publication must reconcile every key after a live refresh on newer inputs.
        UPDATE knowledge.lobbying_report_projection_state
        SET arbitration_initialized = false, request_keys_initialized = false, scoped_applicants = NULL,
            employer_request_sirens = NULL, government_request_keys = NULL
        WHERE singleton AND EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
    ), applicants AS MATERIALIZED (
        SELECT DISTINCT applicant.id
        FROM scoped_stage AS stage
        CROSS JOIN LATERAL unnest(stage.scoped_applicants || affected_applicants) AS applicant(id)
    ), leads AS MATERIALIZED (
        SELECT lead.normalized_name, lead.siren
        FROM applicants
        CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.id) AS lead
    ), keys AS MATERIALIZED (
        SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex') AS request_key, true AS by_person
        FROM leads AS lead
        UNION SELECT siren, false FROM leads
        UNION
        SELECT key.person_request_key, true FROM scoped_stage AS stage
        CROSS JOIN LATERAL unnest(stage.government_request_keys) AS key
        UNION
        SELECT key.siren, false FROM scoped_stage AS stage
        CROSS JOIN LATERAL unnest(stage.government_request_keys) AS key
        UNION
        -- A branch can lose its lead without ever having a projected identity candidate.
        SELECT encode(sha256(convert_to(person.normalized_name, 'UTF8')), 'hex'), true
        FROM applicants
        JOIN knowledge.identity AS applicant ON applicant.id = applicants.id
            AND applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        JOIN knowledge.identity_evidence AS evidence ON evidence.entity_id = applicant.id
        JOIN ingestion.person_observation AS person ON person.observation_id = evidence.observation_id
        UNION
        -- A worker can report a temporarily unavailable lead without an evidence change.
        SELECT request.request_key, request.kind <> 'groupe-sos-news'
        FROM knowledge.enrichment_request AS request
        WHERE request.kind IN ('senate-affiliation-search', 'assemblee-affiliation-search', 'groupe-sos-news')
          AND request.documentary_input IS NOT NULL
          AND request.outcome = 'lead-unavailable' AND request.lease_token IS NULL AND request.next_attempt_at IS NULL
          AND EXISTS (SELECT FROM scoped_stage)
    ), roster_names AS MATERIALIZED (
        SELECT DISTINCT person.normalized_name
        FROM keys
        JOIN read_model.projected_identity AS registry ON registry.source = 'lobbying' AND registry.kind = 'organization'
            AND registry.source_entity_id = 'lobbying:org:SIREN:' || keys.request_key
        JOIN read_model.projected_position AS roster ON roster.organization_id = registry.entity_id
            AND (roster.source, roster.revision, roster.document_id) = (registry.source, registry.revision, registry.document_id)
        JOIN read_model.projected_identity AS person ON person.entity_id = roster.person_id AND person.kind = 'person'
           AND (person.source, person.revision, person.document_id) = (roster.source, roster.revision, roster.document_id)
        WHERE NOT keys.by_person
    ), contributors AS MATERIALIZED (
        SELECT applicant.entity_id
        FROM read_model.projected_identity AS applicant
        JOIN keys ON keys.by_person AND keys.request_key = encode(sha256(convert_to(applicant.normalized_name, 'UTF8')), 'hex')
        WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        UNION
        SELECT applicant.entity_id
        FROM roster_names AS roster
        JOIN read_model.projected_identity AS applicant USING (normalized_name)
        WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
    )
    SELECT CASE WHEN EXISTS (SELECT FROM scoped_stage) THEN
        knowledge.reconcile_professional_affiliation_search_requests(
            ARRAY(SELECT ROW(need.*)::knowledge.professional_affiliation_search_need
                  FROM knowledge.professional_affiliation_search_needs(
                      candidates, ARRAY(SELECT entity_id FROM contributors)) AS need),
            ARRAY(SELECT request_key FROM keys WHERE by_person),
            ARRAY(SELECT request_key FROM keys WHERE NOT by_person)
        )
    ELSE knowledge.reconcile_professional_affiliation_search_requests(
        ARRAY(
            SELECT ROW(need.*)::knowledge.professional_affiliation_search_need
            FROM knowledge.professional_affiliation_search_needs(
                CASE WHEN EXISTS (SELECT FROM current_stage) THEN ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documentary_candidate_projection
                ) ELSE ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
                ) END, NULL
            ) AS need
        ), NULL, NULL
    ) END;
$$;

CREATE FUNCTION knowledge.lobbying_career_uses_source(source text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT $1 IN ('lobbying', 'documented-transitions', 'jorf', 'assemblee', 'assemblee-archives',
                  'assemblee-votes', 'dila', 'hatvp', 'senat', 'senat-votes', 'ethics', 'hatvp-mobility-opinions',
                  'assemblee-hearings', 'entreprises', 'employer-affiliation');
$$;

CREATE FUNCTION knowledge.lobbying_career_depends_on_sources(sources text[])
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (SELECT FROM unnest($1) AS source(key) WHERE knowledge.lobbying_career_uses_source(source.key))
        OR EXISTS (
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
            WHERE batch.source = ANY($1) AND role.affiliation_identity_role = 'mention'
              AND ((role.position_kind = 'institutional_relations'
                    AND (role.affiliation_hearing_on IS NOT NULL OR role.source_published_on IS NOT NULL))
                   OR (role.position_kind = 'professional_affiliation' AND role.affiliation_hearing_on IS NOT NULL
                       AND role.normalized_title IN ('directeur general', 'directrice generale'))
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'observed_current'
                       AND role.source_published_on IS NOT NULL)
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
                       AND EXISTS (SELECT FROM ingestion.observation AS assertion
                                   WHERE assertion.id = role.observation_id AND assertion.assertion_kind = 'declaration')
                       AND role.source_published_on IS NOT NULL))
        );
$$;

CREATE FUNCTION knowledge.lobbying_career_publication_pending()
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT knowledge.lobbying_career_depends_on_sources(ARRAY(
        SELECT accepted.source FROM ingestion.batch AS accepted
        LEFT JOIN knowledge.source_projection AS projected USING (source)
        WHERE accepted.publication_scope = ''
          AND accepted.revision > coalesce(projected.revision, 0)
        UNION
        SELECT accepted.source FROM ingestion.source_scope AS accepted
        JOIN knowledge.scope_projection AS projected USING (source, scope)
        WHERE accepted.revision > projected.revision
    ));
$$;

-- Check publication readiness and collect the affected keys and their evidence in one snapshot.
WITH publication AS MATERIALIZED (
    SELECT knowledge.lobbying_career_publication_pending() AS pending
), postponed_registry AS (
    UPDATE knowledge.registry_followup SET other_inputs_changed = true
    WHERE kind = 'careers' AND (SELECT pending FROM publication)
)
SELECT CASE WHEN publication.pending THEN
    knowledge.retain_lobbying_career_recheck(false, NULL, true)
ELSE (
    WITH keys AS MATERIALIZED (
        SELECT DISTINCT person_request_key
        FROM knowledge.lobbying_branch_affiliation_search_needs(NULL)
    ), contributors AS MATERIALIZED (
        SELECT ARRAY(
            SELECT applicant.entity_id
            FROM read_model.projected_identity AS applicant
            JOIN keys ON keys.person_request_key = encode(sha256(convert_to(applicant.normalized_name, 'UTF8')), 'hex')
            WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        ) AS ids
    )
    SELECT CASE WHEN cardinality(ids) > 0 THEN
        knowledge.reconcile_professional_affiliation_search_requests(
            ARRAY(
                SELECT ROW(need.*)::knowledge.professional_affiliation_search_need
                FROM knowledge.professional_affiliation_search_needs(ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
                ), ids) AS need
            ), ARRAY(SELECT person_request_key FROM keys), '{}')
        END
    FROM contributors
) END
FROM publication;
