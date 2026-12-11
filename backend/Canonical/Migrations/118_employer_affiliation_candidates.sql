-- Resolve the local clues once for each kind of independent affiliation evidence.
CREATE FUNCTION knowledge.mobility_title_key(title text)
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT regexp_replace(title, '^responsable des affaires publiques( |$)', 'responsable affaires publiques\1');
$$;

CREATE FUNCTION knowledge.lobbying_mobility_leads()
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
        SELECT claimant.entity_id AS canonical_id, claimant.observation_id AS canonical_proof,
               claimant.normalized_name, btrim(applicant.given_name) AS given_name,
               btrim(applicant.family_name) AS family_name, former.observation_id AS former_proof,
               former.effective_to AS cabinet_end, decision.observation_id AS appointment_proof,
               claim.observed_on AS opinion_date, planned.observation_id AS planned_role,
               proposal.external_id AS plan_key, company.observation_id AS planned_company, company.normalized_name AS company_name,
               knowledge.mobility_title_key(planned.normalized_title) AS proposed_title
        FROM read_model.projected_position AS assignment
        JOIN ingestion.position_observation AS former ON former.observation_id = assignment.observation_id
        JOIN ingestion.public_observation AS claim ON (claim.id, claim.batch_id) = (former.observation_id, former.batch_id)
            AND claim.assertion_kind = 'official_record'
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (former.batch_id, assignment.source, assignment.revision, assignment.document_id)
        JOIN ingestion.document AS notice ON notice.id = batch.document_id
        JOIN read_model.projected_identity AS claimant ON claimant.entity_id = assignment.person_id
            AND (claimant.source, claimant.revision, claimant.document_id) = (batch.source, batch.revision, batch.document_id)
            AND claimant.kind = 'person'
        JOIN ingestion.person_observation AS applicant ON (applicant.observation_id, applicant.batch_id, applicant.source_entity_id) =
            (claimant.observation_id, batch.id, former.person_key)
        JOIN ingestion.public_observation AS named ON (named.id, named.batch_id, named.observed_on) =
            (applicant.observation_id, batch.id, claim.observed_on) AND named.assertion_kind = 'official_record'
        JOIN read_model.nominal_identity_link_evidence AS nominal ON (nominal.claim_observation_id, nominal.canonical_id) =
            (former.observation_id, claimant.entity_id)
        JOIN read_model.nominal_decision AS decision ON (decision.observation_id, decision.subject_id) =
            (nominal.decision_observation_id, nominal.alias_id) AND decision.source = 'jorf'
            AND decision.decision_kind = 'nomination' AND decision.normalized_name = claimant.normalized_name
        JOIN ingestion.public_observation AS act ON act.id = decision.observation_id AND act.assertion_kind = 'official_decision'
        JOIN read_model.identity_document_proof AS appointee ON appointee.entity_id = decision.subject_id
            AND appointee.source = decision.source AND appointee.normalized_name = claimant.normalized_name
        JOIN ingestion.observation AS proposal ON proposal.batch_id = batch.id AND proposal.kind = 'position'
            AND proposal.visibility = 'restricted'
        JOIN ingestion.position_observation AS planned ON planned.observation_id = proposal.id
            AND planned.person_key = former.person_key AND planned.temporal_status = 'planned'
        JOIN ingestion.organization_observation AS company ON (company.batch_id, company.source_entity_id) =
            (batch.id, planned.organization_key)
        WHERE assignment.source = 'hatvp-mobility-opinions'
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
              former.observation_id, planned.observation_id, company.observation_id)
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
        JOIN ingestion.public_observation AS represented ON (represented.id, represented.batch_id) = (role.observation_id, batch.id)
            AND represented.assertion_kind = 'declaration' AND represented.locator ~ '\.collaborateurs\[[0-9]+\]$'
        JOIN ingestion.public_observation AS named ON (named.id, named.batch_id, named.source_record_id, named.locator) =
            (person.observation_id, batch.id, represented.source_record_id, represented.locator) AND named.assertion_kind = 'declaration'
        JOIN ingestion.public_observation AS registrant ON (registrant.id, registrant.batch_id, registrant.source_record_id) =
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

CREATE OR REPLACE FUNCTION knowledge.lobbying_recent_mobility_candidates(canonical uuid DEFAULT NULL, alias uuid DEFAULT NULL)
RETURNS TABLE (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH reports AS MATERIALIZED (
        SELECT opinion.*, person.entity_id AS report_person, person.observation_id AS report_person_proof,
               organization.observation_id AS report_organization_proof, position.observation_id AS report_position_proof
        FROM knowledge.lobbying_mobility_leads() AS opinion
        JOIN read_model.projected_identity AS person ON person.source = 'assemblee-hearings' AND person.kind = 'person'
            AND person.normalized_name = opinion.normalized_name
        JOIN read_model.projected_position AS position ON position.person_id = person.entity_id
            AND (position.source, position.revision, position.document_id) = (person.source, person.revision, person.document_id)
        JOIN ingestion.position_observation AS role ON role.observation_id = position.observation_id
            AND role.person_key = person.source_entity_id
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (role.batch_id, position.source, position.revision, position.document_id)
        JOIN ingestion.document AS report ON report.id = batch.document_id
        JOIN read_model.projected_identity AS organization ON organization.entity_id = position.organization_id
            AND (organization.source, organization.revision, organization.document_id) = (batch.source, batch.revision, batch.document_id)
            AND organization.kind = 'organization' AND organization.source_entity_id = role.organization_key
            AND organization.normalized_name = opinion.company_name
        JOIN ingestion.public_observation AS title ON (title.id, title.batch_id, title.source_record_id, title.observed_on) =
            (role.observation_id, batch.id, batch.publication_scope, report.published_on) AND title.assertion_kind = 'official_record'
        JOIN ingestion.public_observation AS named ON (named.id, named.batch_id, named.source_record_id, named.observed_on) =
            (person.observation_id, batch.id, batch.publication_scope, report.published_on) AND named.assertion_kind = 'official_record'
        JOIN ingestion.public_observation AS employer ON (employer.id, employer.batch_id, employer.source_record_id, employer.observed_on) =
            (organization.observation_id, batch.id, batch.publication_scope, report.published_on) AND employer.assertion_kind = 'official_record'
        WHERE ($1 IS NULL OR opinion.canonical_id = $1)
          AND batch.publication_scope <> '' AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          AND report.external_id = batch.publication_scope
          AND report.url = 'https://www.assemblee-nationale.fr/dyn/opendata/' || batch.publication_scope || '.html'
          AND role.position_kind = 'institutional_relations' AND role.temporal_status = 'unknown' AND NOT role.temporal_conflict
          AND role.effective_from IS NULL AND role.effective_to IS NULL AND role.source_published_on = report.published_on
          AND report.published_on > greatest(opinion.opinion_date, opinion.cabinet_end)
          AND NOT read_model.documentary_exclusion_applies(opinion.canonical_id, person.entity_id, '{}')
          AND knowledge.mobility_title_key(role.normalized_title) = opinion.proposed_title
    ), ranked_reports AS (
        SELECT match.*, row_number() OVER (
            PARTITION BY match.canonical_id, match.planned_role, match.registry_position_proof
            ORDER BY match.report_person_proof, match.report_position_proof
        ) AS report_rank
        FROM reports AS match
    )
    SELECT ROW(match.canonical_id, endpoint.entity_id, match.siren, match.canonical_proof, endpoint.person_proof,
               match.report_organization_proof, match.registry_organization_proof, match.report_position_proof,
               match.registry_position_proof, match.former_proof, match.report_person_proof, NULL::bigint,
               'lobbying_representative'::text, match.appointment_proof)::knowledge.lobbying_documented_identity_link,
           match.planned_role, match.planned_company, match.legal_organization_observation_id
    FROM ranked_reports AS match
    CROSS JOIN LATERAL (
        SELECT match.report_person, match.report_person_proof
        UNION ALL
        SELECT match.registry_person, match.registry_person_proof WHERE match.report_rank = 1
    ) AS endpoint(entity_id, person_proof)
    WHERE $2 IS NULL OR endpoint.entity_id = $2;
$$;

CREATE VIEW knowledge.employer_affiliation_request AS
SELECT encode(sha256(convert_to(
           jsonb_build_array(lead.plan_key, lead.siren, lead.website_origin)::text, 'UTF8')), 'hex') AS request_key,
       lead.*
FROM knowledge.lobbying_mobility_leads() AS lead
WHERE lead.website_origin ~ '^https?://[^/]+$' AND lead.registry_title = lead.proposed_title;

CREATE VIEW knowledge.employer_affiliation_needed AS
SELECT lead.* FROM knowledge.employer_affiliation_request AS lead
WHERE NOT EXISTS (
    SELECT FROM knowledge.lobbying_recent_mobility_candidates() AS report
    WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
          (lead.planned_role, lead.registry_position_proof)
);

CREATE FUNCTION knowledge.lobbying_employer_affiliation_candidates()
RETURNS TABLE (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH employer_roles AS MATERIALIZED (
        SELECT lead.*, person.entity_id AS profile_person, person.observation_id AS profile_person_proof,
               company.observation_id AS profile_organization_proof, position.observation_id AS profile_position_proof
        FROM knowledge.employer_affiliation_request AS lead
        JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('employer-affiliation', lead.request_key)
        JOIN knowledge.scope_projection AS published USING (source, scope, revision)
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
            (scope.source, scope.scope, scope.revision)
        JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
        JOIN read_model.projected_position AS position ON (position.observation_id, position.source, position.revision) =
            (role.observation_id, batch.source, batch.revision)
        JOIN read_model.projected_identity AS person ON (person.entity_id, person.source, person.revision) =
            (position.person_id, batch.source, batch.revision) AND person.normalized_name = lead.normalized_name
        JOIN read_model.projected_identity AS company ON (company.entity_id, company.source, company.revision) =
            (position.organization_id, batch.source, batch.revision) AND company.normalized_name = lead.company_name
        JOIN ingestion.organization_observation AS employer ON employer.observation_id = company.observation_id
            AND employer.batch_id = batch.id AND employer.registry_identifiers = ARRAY['siren:' || lead.siren]
        JOIN ingestion.public_observation AS affiliation ON (affiliation.id, affiliation.batch_id) =
            (role.observation_id, batch.id) AND affiliation.assertion_kind = 'declaration'
        JOIN ingestion.public_observation AS applicant ON (applicant.id, applicant.batch_id) =
            (person.observation_id, batch.id) AND applicant.assertion_kind = 'declaration'
        JOIN ingestion.public_observation AS publisher ON (publisher.id, publisher.batch_id) =
            (company.observation_id, batch.id) AND publisher.assertion_kind = 'declaration'
        JOIN ingestion.observation_document AS role_document ON role_document.observation_id = affiliation.id
        JOIN ingestion.observation_document AS organization_document ON organization_document.observation_id = publisher.id
        JOIN ingestion.document AS biography ON biography.id = role_document.document_id
        JOIN ingestion.document AS legal_notice ON legal_notice.id = organization_document.document_id
        WHERE lead.legal_organization_observation_id IS NOT NULL AND biography.id <> legal_notice.id
          AND starts_with(biography.url, regexp_replace(lead.website_origin, '^http:', 'https:') || '/')
          AND starts_with(legal_notice.url, regexp_replace(lead.website_origin, '^http:', 'https:') || '/')
          AND role.position_kind = 'professional_affiliation' AND role.temporal_status = 'observed_current'
          AND NOT role.temporal_conflict AND role.effective_to IS NULL
          AND affiliation.observed_on > greatest(lead.opinion_date, lead.cabinet_end)
          AND (role.effective_from IS NULL OR role.effective_from > greatest(lead.opinion_date, lead.cabinet_end))
          AND (knowledge.mobility_title_key(role.normalized_title) = lead.registry_title OR
               starts_with(knowledge.mobility_title_key(role.normalized_title), lead.registry_title || ' au pole '))
    )
    SELECT ROW(found.canonical_id, endpoint.entity_id, found.siren, found.canonical_proof, endpoint.person_proof,
               found.profile_organization_proof, found.registry_organization_proof, found.profile_position_proof,
               found.registry_position_proof, found.former_proof, found.profile_person_proof, NULL::bigint,
               'lobbying_representative'::text, found.appointment_proof)::knowledge.lobbying_documented_identity_link,
           found.planned_role, found.planned_company, found.legal_organization_observation_id
    FROM employer_roles AS found
    CROSS JOIN LATERAL (VALUES (found.profile_person, found.profile_person_proof),
                               (found.registry_person, found.registry_person_proof)) AS endpoint(entity_id, person_proof);
$$;

CREATE OR REPLACE VIEW knowledge.lobbying_documented_candidate AS
WITH reports AS MATERIALIZED (
    SELECT * FROM knowledge.lobbying_recent_mobility_candidates()
), evidence AS MATERIALIZED (
    SELECT ROW(previous.*)::knowledge.lobbying_documented_identity_link AS proof,
           NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id
    FROM (
        SELECT * FROM knowledge.lobbying_documented_association_candidates()
        UNION
        SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
    ) AS previous
    WHERE read_model.lobbying_documented_proof_visible(ROW(previous.*)::knowledge.lobbying_documented_identity_link)
    UNION ALL
    SELECT * FROM reports
    UNION ALL
    SELECT employer.* FROM knowledge.lobbying_employer_affiliation_candidates() AS employer
    WHERE NOT EXISTS (
        SELECT FROM reports AS report
        WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
              (employer.planned_position_observation_id, (employer.proof).registry_position_observation_id)
    )
), visible AS (
    SELECT evidence.*, count(*) OVER (PARTITION BY (proof).canonical_id, (proof).alias_id) AS pair_proofs
    FROM evidence
    WHERE (proof).canonical_id <> (proof).alias_id
), distinct_pairs AS MATERIALIZED (
    SELECT visible.*, knowledge.lobbying_documentary_competition_scope(proof) AS competition_scope FROM visible
    WHERE pair_proofs = 1 AND NOT EXISTS (
        SELECT FROM visible AS duplicate
        WHERE duplicate.pair_proofs > 1 AND (
            (duplicate.proof).alias_id = (visible.proof).alias_id OR (
                (duplicate.proof).canonical_id = (visible.proof).canonical_id AND
                knowledge.lobbying_documentary_competition_scope(duplicate.proof) =
                    knowledge.lobbying_documentary_competition_scope(visible.proof)
            )
        )
    )
), incoming AS MATERIALIZED (
    SELECT coalesce(array_agg(proof), '{}') AS proofs FROM distinct_pairs
), allowed AS MATERIALIZED (
    SELECT distinct_pairs.* FROM distinct_pairs CROSS JOIN incoming
    WHERE NOT read_model.documentary_exclusion_applies((proof).canonical_id, (proof).alias_id, incoming.proofs)
)
SELECT (candidate.proof).*, candidate.proof AS evidence, candidate.competition_scope,
       candidate.planned_position_observation_id, candidate.planned_organization_observation_id,
       candidate.legal_organization_observation_id
FROM allowed AS candidate
WHERE (candidate.proof).cabinet_decision_observation_id IS NULL
   OR EXISTS (
       SELECT FROM knowledge.identity_evidence AS publisher
       WHERE publisher.observation_id = (candidate.proof).publisher_person_observation_id
         AND publisher.entity_id = (candidate.proof).canonical_id
   ) OR EXISTS (
       SELECT FROM allowed AS companion
       WHERE ((companion.proof).canonical_id, (companion.proof).cabinet_decision_observation_id,
              (companion.proof).registry_position_observation_id) =
             ((candidate.proof).canonical_id, (candidate.proof).cabinet_decision_observation_id, (candidate.proof).registry_position_observation_id)
         AND (companion.proof).alias_id <> (candidate.proof).alias_id
         AND (candidate.planned_position_observation_id IS NULL OR (
             companion.planned_position_observation_id = candidate.planned_position_observation_id AND
             ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
             ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
         ))
   );

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
LEFT JOIN ingestion.position_observation AS publisher_role ON publisher_role.observation_id = proof.publisher_position_observation_id
LEFT JOIN ingestion.batch AS publisher_batch ON publisher_batch.id = publisher_role.batch_id
LEFT JOIN LATERAL (
    SELECT mobility.legal_organization_observation_id
    FROM (
        SELECT event.id FROM knowledge.identity_resolution_transition AS event
        WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
              (proof.canonical_observation_id, proof.alias_observation_id, 'documented_lobbying_career', 1)
        ORDER BY event.id DESC LIMIT 1
    ) AS transition
    JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
) AS recent ON true
CROSS JOIN LATERAL (VALUES
    (1, CASE WHEN proof.registry_role_kind = 'lobbying_representative' THEN 'lobbying_registry_representation'
             ELSE 'lobbying_registry_management' END, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_role'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_report_role' ELSE 'publisher_management' END, proof.publisher_position_observation_id),
    (4, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_organization'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_organization'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_registry_siren' ELSE 'publisher_siren' END, proof.publisher_organization_observation_id),
    (5, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_actor'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_actor'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_mobility_opinion' ELSE 'publisher_biography' END, proof.publisher_person_observation_id),
    (6, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'former_ministerial_cabinet'
             WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id),
    (9, 'appointment', proof.cabinet_decision_observation_id),
    (10, 'cabinet_registry_siren', recent.legal_organization_observation_id),
    (11, 'appointment_issuer', CASE WHEN recent.legal_organization_observation_id IS NOT NULL
                                   THEN proof.cabinet_decision_observation_id END)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;
