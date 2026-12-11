-- Exclusions also apply between the independent subjects used by a documentary proof.
CREATE OR REPLACE FUNCTION read_model.signed_cabinet_appointment_fact_at(position_id bigint)
RETURNS TABLE (kind text, effective_on date, supporting_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT evidence.kind, evidence.effective_on, evidence.supporting_observation_id
    FROM knowledge.position_fact_evidence AS evidence
    JOIN knowledge.reconcilable_signed_cabinet_appointment AS signed
      ON (signed.claim_observation_id, signed.decision_observation_id, signed.rule_version, signed.method, signed.effective_on) =
         (evidence.position_observation_id, evidence.supporting_observation_id,
          evidence.identity_rule_version, evidence.identity_method, evidence.effective_on)
    WHERE evidence.position_observation_id = position_id AND evidence.kind = 'appointment'
      AND read_model.signed_cabinet_appointment_proof_is_current(signed.claim_observation_id,
          signed.decision_observation_id, signed.claimant_id, signed.subject_id, signed.normalized_name, signed.effective_on)
      AND (signed.state = 'confirmed' OR NOT EXISTS (
          SELECT
          FROM knowledge.signed_cabinet_appointment_candidate AS peer
          WHERE peer.subject_id = signed.subject_id AND peer.claimant_id <> signed.claimant_id
            AND peer.decision_observation_id = signed.decision_observation_id
            AND (NOT read_model.signed_cabinet_appointment_proof_is_current(peer.claim_observation_id,
                     peer.decision_observation_id, peer.claimant_id, peer.subject_id, peer.normalized_name, peer.effective_on)
                 OR read_model.documentary_exclusion_applies(signed.claimant_id, peer.claimant_id, '{}'))
      ));
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_attested_employment_leads(employment_id bigint DEFAULT NULL)
RETURNS TABLE (proof knowledge.lobbying_documented_identity_link, registry_document_id bigint)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH opinions AS MATERIALIZED (
        SELECT assignment.person_id AS canonical_id, applicant.observation_id AS canonical_proof,
               applicant.normalized_name, lower(btrim(applicant.given_name)) AS given_name,
               lower(btrim(applicant.family_name)) AS family_name, former.observation_id AS former_proof,
               decision.observation_id AS appointment_proof, decision.subject_id AS appointment_subject_id,
               employment.observation_id AS employment_proof,
               employer.normalized_name AS employer_name, employment.normalized_title AS employment_title
        FROM read_model.projected_position AS assignment
        JOIN ingestion.position_observation AS employment ON employment.observation_id = assignment.observation_id
            AND employment.position_kind = 'professional_affiliation' AND employment.temporal_status = 'observed_current'
            AND NOT employment.temporal_conflict AND employment.effective_from_precision = 'month'
            AND employment.effective_to IS NULL AND employment.normalized_title <> ''
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (employment.batch_id, assignment.source, assignment.revision, assignment.document_id)
        JOIN ingestion.document AS notice ON notice.id = batch.document_id
        JOIN ingestion.person_observation AS applicant ON (applicant.batch_id, applicant.source_entity_id) =
            (batch.id, employment.person_key) AND applicant.normalized_name <> ''
        JOIN knowledge.identity_evidence AS applicant_binding ON (applicant_binding.observation_id, applicant_binding.entity_id) =
            (applicant.observation_id, assignment.person_id)
        JOIN ingestion.organization_observation AS employer ON (employer.batch_id, employer.source_entity_id) =
            (batch.id, employment.organization_key) AND employer.organization_kind = 'documented_organization'
            AND employer.normalized_name <> ''
        JOIN knowledge.identity_evidence AS employer_binding ON (employer_binding.observation_id, employer_binding.entity_id) =
            (employer.observation_id, assignment.organization_id)
        JOIN ingestion.public_observation_by_id(employment.observation_id) AS employed ON employed.assertion_kind = 'official_record'
        JOIN ingestion.public_observation_by_id(applicant.observation_id) AS named ON named.assertion_kind = 'official_record'
            AND named.observed_on = employed.observed_on
        JOIN ingestion.public_observation_by_id(employer.observation_id) AS company ON company.assertion_kind = 'official_record'
            AND (company.observed_on, company.locator) = (employed.observed_on, employed.locator)
        JOIN read_model.projected_position AS past ON (past.person_id, past.source, past.revision, past.document_id) =
            (assignment.person_id, assignment.source, assignment.revision, assignment.document_id)
            AND past.organization_id <> assignment.organization_id
        JOIN ingestion.position_observation AS former ON (former.observation_id, former.batch_id, former.person_key) =
            (past.observation_id, batch.id, employment.person_key)
            AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended' AND NOT former.temporal_conflict
            AND former.effective_from_precision = 'day' AND former.effective_to_precision = 'day'
            AND former.effective_from < former.effective_to AND former.effective_to < employment.effective_from
        JOIN ingestion.public_observation_by_id(former.observation_id) AS cabinet ON cabinet.assertion_kind = 'official_record'
            AND cabinet.observed_on = employed.observed_on
        JOIN read_model.signed_cabinet_appointment_fact_at(former.observation_id) AS appointment ON appointment.kind = 'appointment'
            AND appointment.effective_on = former.effective_from
        JOIN LATERAL (
            SELECT act.observation_id, act.subject_id FROM read_model.nominal_decision AS act
            WHERE act.observation_id = appointment.supporting_observation_id
              AND act.source = 'jorf' AND act.decision_kind = 'nomination' AND act.normalized_name = applicant.normalized_name
              AND act.article_id ~ '^JORFARTI[0-9]{12}$' AND act.effective_on = former.effective_from
              AND act.published_on < employment.effective_from
            OFFSET 0
        ) AS decision ON true
        JOIN ingestion.public_observation_by_id(decision.observation_id) AS act ON act.assertion_kind = 'official_decision'
        WHERE ($1 IS NULL OR employment.observation_id = $1)
          AND assignment.source = 'hatvp-mobility-opinions' AND batch.publication_scope <> ''
          AND notice.url ~ '^https://www\.hatvp\.fr/wordpress/wp-content/uploads/[^?#]+\.[pP][dD][fF]$'
          AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          AND employment.effective_from <= employed.observed_on
          AND btrim(applicant.given_name) <> '' AND btrim(applicant.family_name) <> ''
          AND read_model.search_identity_is_current(decision.subject_id)
          AND NOT read_model.documentary_exclusion_applies(assignment.person_id, decision.subject_id, '{}')
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer WHERE issuer.observation_id = decision.observation_id
          )
    ), roster_matches AS MATERIALIZED (
        SELECT opinion.*, person.entity_id AS registry_person, person.observation_id AS registry_person_proof,
               organization.entity_id AS registry_organization, declaration.observation_id AS registry_organization_proof,
               role.observation_id AS registry_position_proof, batch.document_id AS registry_document_id,
               substring(declaration.registry_identifiers[1] FROM '^siren:([0-9]{9})$') AS siren,
               count(*) OVER (PARTITION BY opinion.employment_proof) AS matches
        FROM opinions AS opinion
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying' AND organization.kind = 'organization'
            AND organization.normalized_name = opinion.employer_name
        JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = organization.observation_id
            AND declaration.source_entity_id = organization.source_entity_id
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (declaration.batch_id, organization.source, organization.revision, organization.document_id)
        JOIN ingestion.document AS export ON export.id = batch.document_id
        JOIN read_model.projected_position AS position ON position.organization_id = organization.entity_id
            AND (position.source, position.revision, position.document_id) = (batch.source, batch.revision, batch.document_id)
        JOIN ingestion.position_observation AS role ON (role.observation_id, role.batch_id, role.organization_key) =
            (position.observation_id, batch.id, declaration.source_entity_id)
            AND role.position_kind = 'lobbying_representative' AND role.normalized_title = opinion.employment_title
        JOIN read_model.projected_identity AS person ON (person.entity_id, person.source, person.revision, person.document_id) =
            (position.person_id, batch.source, batch.revision, batch.document_id) AND person.kind = 'person'
            AND person.source_entity_id = role.person_key AND person.normalized_name = opinion.normalized_name
        JOIN ingestion.person_observation AS name ON (name.observation_id, name.batch_id) = (person.observation_id, batch.id)
            AND lower(btrim(name.given_name)) = opinion.given_name AND lower(btrim(name.family_name)) = opinion.family_name
        JOIN ingestion.public_observation_by_id(role.observation_id) AS represented ON represented.assertion_kind = 'declaration'
            AND represented.locator ~ '\.collaborateurs\[[0-9]+\]$'
        JOIN ingestion.public_observation_by_id(person.observation_id) AS named ON named.assertion_kind = 'declaration'
            AND (named.source_record_id, named.locator) = (represented.source_record_id, represented.locator)
        JOIN ingestion.public_observation_by_id(declaration.observation_id) AS registrant ON registrant.assertion_kind = 'declaration'
            AND registrant.source_record_id = declaration.source_entity_id AND registrant.locator ~ '^\$\.publications\[[0-9]+\]$'
            AND regexp_replace(represented.locator, '\.collaborateurs\[[0-9]+\]$', '') = registrant.locator
        WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
          AND read_model.source_edition_is_current(batch.source, batch.revision)
          AND export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND declaration.organization_kind = 'registered_interest_organization' AND declaration.invalid_siret IS NOT TRUE
          AND cardinality(declaration.registry_identifiers) = 1 AND declaration.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
          AND declaration.source_entity_id = 'lobbying:org:SIREN:' || substring(declaration.registry_identifiers[1] FROM 7)
    )
    SELECT ROW(found.canonical_id, found.registry_person, found.siren, found.canonical_proof, found.registry_person_proof,
               legal.observation_id, found.registry_organization_proof, found.employment_proof,
               found.registry_position_proof, found.former_proof, found.canonical_proof, NULL::bigint,
               'lobbying_representative'::text, found.appointment_proof)::knowledge.lobbying_documented_identity_link,
           found.registry_document_id
    FROM roster_matches AS found
    LEFT JOIN LATERAL (
        SELECT official.observation_id, official.normalized_name
        FROM read_model.lobbying_legal_unit_identity_evidence AS evidence
        JOIN ingestion.organization_observation AS official ON official.observation_id = evidence.canonical_observation_id
        JOIN ingestion.public_observation_by_id(official.observation_id) AS verified ON verified.assertion_kind = 'official_record'
        WHERE (evidence.alias_id, evidence.alias_observation_id, evidence.siren) =
            (found.registry_organization, found.registry_organization_proof, found.siren)
        OFFSET 0
    ) AS legal ON true
    WHERE found.matches = 1 AND found.canonical_id <> found.registry_person
      AND (legal.observation_id IS NULL OR legal.normalized_name = found.employer_name)
      AND NOT read_model.documentary_exclusion_applies(found.canonical_id, found.registry_person, '{}')
      AND NOT read_model.documentary_exclusion_applies(found.appointment_subject_id, found.registry_person, '{}');
$$;
