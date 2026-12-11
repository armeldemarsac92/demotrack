-- Serialize with documentary reconciliation while invalidating its cached inputs.
SELECT pg_advisory_xact_lock(501794120947239668);

-- A whole usage label from the current public HATVP registration can open a SIREN lookup.
-- When using it as evidence, also rule out a competing accepted legal denomination.
CREATE FUNCTION read_model.mobility_registry_usage_name_matches(
    registration_observation bigint, label text, check_legal_rivals boolean DEFAULT false)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS registration
        JOIN knowledge.lobbying_siren_identity_proof AS public_registration
            ON public_registration.observation_id = registration.observation_id
        WHERE registration.observation_id = $1 AND registration.usage_name IS NOT NULL
          AND read_model.mobility_employer_label_key(registration.usage_name) = read_model.mobility_employer_label_key($2)
          AND NOT EXISTS (
              SELECT FROM (
                  SELECT rival.observation_id, rival.batch_id, rival.source_entity_id
                  FROM ingestion.organization_observation AS rival
                  WHERE rival.batch_id = registration.batch_id
                    AND rival.organization_kind = 'registered_interest_organization' AND rival.usage_name IS NOT NULL
                    AND read_model.mobility_employer_label_key(rival.usage_name) = read_model.mobility_employer_label_key($2)
                  UNION ALL
                  SELECT rival.observation_id, rival.batch_id, rival.source_entity_id
                  FROM ingestion.organization_observation AS rival
                  WHERE rival.batch_id = registration.batch_id
                    AND rival.organization_kind = 'registered_interest_organization'
                    AND read_model.mobility_employer_label_key(rival.display_name) = read_model.mobility_employer_label_key($2)
              ) AS rival
              JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof
                  ON (active_proof.batch_id, active_proof.external_id, active_proof.source_record_id) =
                      (rival.batch_id, rival.source_entity_id, rival.source_entity_id)
                  AND active_proof.assertion_kind = 'declaration' AND active_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
              WHERE rival.observation_id <> registration.observation_id
          )
          AND (NOT $3 OR NOT EXISTS (
              -- An accepted legal observation can introduce a rival before it projects.
              SELECT FROM ingestion.organization_observation AS rival
              JOIN ingestion.legal_unit_observation AS checked
                  ON checked.batch_id = rival.batch_id AND checked.outcome = 'checked'
              JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.publication_scope) =
                  (checked.batch_id, 'entreprises', checked.siren)
              JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
                  (batch.source, checked.siren, batch.revision)
              JOIN ingestion.document AS notice ON (notice.id, notice.source) = (batch.document_id, batch.source)
                  AND notice.url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || checked.siren
              JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof
                  ON (active_proof.batch_id, active_proof.external_id, active_proof.source_record_id) =
                      (rival.batch_id, rival.source_entity_id, rival.source_entity_id)
                  AND active_proof.assertion_kind = 'official_record' AND active_proof.locator = '$.results[0]'
              WHERE rival.organization_kind = 'legal_unit' AND checked.siren <> public_registration.reference_id
                AND rival.source_entity_id = 'entreprises:siren:' || checked.siren
                AND rival.registry_identifiers = ARRAY['siren:' || checked.siren]
                AND rival.invalid_siret IS NOT TRUE
                AND read_model.mobility_employer_label_key(rival.display_name) = read_model.mobility_employer_label_key($2)
          ))
    );
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_mobility_leads(canonical uuid)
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
        SELECT * FROM knowledge.lobbying_mobility_opinions($1)
    ), matched AS MATERIALIZED (
        SELECT opinion.*, person.entity_id AS registry_person, person.observation_id AS registry_person_proof,
               organization.entity_id AS registry_organization, organization.observation_id AS registry_organization_proof,
               position.observation_id AS registry_position_proof, substring(declaration.registry_identifiers[1] FROM 7) AS siren,
               organization.display_name AS employer_name, knowledge.mobility_title_key(role.normalized_title) AS registry_title,
               CASE WHEN cardinality(registrant.document_references) = 1
                    THEN registrant.document_references[1] END AS website_origin, batch.document_id AS registry_document_id
        FROM opinions AS opinion
        JOIN ingestion.organization_observation AS company ON company.observation_id = opinion.planned_company
        CROSS JOIN LATERAL (
            SELECT primary_name.observation_id
            FROM read_model.projected_identity AS primary_name
            WHERE primary_name.source = 'lobbying' AND primary_name.kind = 'organization'
              AND primary_name.normalized_name = opinion.company_name
            UNION
            SELECT usage_name.observation_id
            FROM ingestion.organization_observation AS usage_name
            WHERE usage_name.organization_kind = 'registered_interest_organization' AND usage_name.usage_name IS NOT NULL
              AND read_model.mobility_employer_label_key(usage_name.usage_name) =
                  read_model.mobility_employer_label_key(company.display_name)
        ) AS labels
        JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = labels.observation_id
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying' AND organization.kind = 'organization'
            AND (organization.observation_id, organization.source_entity_id) = (declaration.observation_id, declaration.source_entity_id)
            AND ((organization.normalized_name = opinion.company_name
                  AND read_model.mobility_employer_terminal_plus_matches(company.display_name, declaration.display_name))
                 OR read_model.mobility_registry_usage_name_matches(declaration.observation_id, company.display_name))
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
          AND declaration.invalid_siret IS NOT TRUE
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
        JOIN ingestion.organization_observation AS company ON company.observation_id = match.planned_company
        JOIN ingestion.organization_observation AS registration ON registration.observation_id = match.registry_organization_proof
        JOIN ingestion.organization_observation AS official ON official.observation_id = evidence.canonical_observation_id
        WHERE (evidence.alias_id, evidence.alias_observation_id, evidence.siren) =
            (match.registry_organization, match.registry_organization_proof, match.siren)
          AND CASE WHEN registration.normalized_name = match.company_name
                       AND read_model.mobility_employer_terminal_plus_matches(company.display_name, registration.display_name)
              THEN official.normalized_name = match.company_name
                   AND read_model.mobility_employer_terminal_plus_matches(company.display_name, official.display_name)
              ELSE read_model.mobility_employer_label_key(official.display_name) =
                       read_model.mobility_employer_label_key(registration.display_name)
                   AND read_model.mobility_registry_usage_name_matches(registration.observation_id, company.display_name, true)
          END
    ) AS legal ON true;
$$;

CREATE OR REPLACE FUNCTION read_model.mobility_report_employer_matches(
    reported_position bigint, reported_organization bigint, planned_organization bigint, legal_organization bigint)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS reported
        JOIN ingestion.organization_observation AS planned ON planned.observation_id = $3
        LEFT JOIN ingestion.organization_observation AS legal ON legal.observation_id = $4
        WHERE reported.observation_id = $2 AND (
            (read_model.mobility_employer_terminal_plus_matches(planned.display_name, reported.display_name)
             AND (legal.observation_id IS NULL
                  OR (legal.normalized_name = planned.normalized_name
                      AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, legal.display_name)))
             AND (
                 reported.normalized_name = planned.normalized_name
                 OR (legal.organization_kind = 'legal_unit' AND legal.acronym = planned.acronym
                     AND EXISTS (
                         SELECT FROM ingestion.position_observation AS position
                         WHERE position.observation_id = $1 AND (position.batch_id, position.organization_key) =
                               (reported.batch_id, reported.source_entity_id)
                           AND lower(position.affiliation_organization_label) = lower(legal.acronym)
                     )
                     AND NOT EXISTS (
                         SELECT FROM ingestion.organization_observation AS rival
                         JOIN ingestion.legal_unit_observation AS checked ON checked.batch_id = rival.batch_id AND checked.outcome = 'checked'
                         JOIN ingestion.batch AS batch ON batch.id = checked.batch_id AND batch.source = 'entreprises'
                         JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
                             (batch.source, checked.siren, batch.revision)
                         JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof ON active_proof.batch_id = batch.id
                         WHERE rival.organization_kind = 'legal_unit'
                           AND (rival.acronym = legal.acronym OR rival.normalized_name = lower(legal.acronym))
                           AND rival.registry_identifiers = ARRAY['siren:' || checked.siren]
                           AND rival.registry_identifiers <> legal.registry_identifiers
                     ))
             ))
            OR (legal.organization_kind = 'legal_unit' AND EXISTS (
                SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS registry
                JOIN ingestion.organization_observation AS registration ON registration.observation_id = registry.alias_observation_id
                WHERE registry.canonical_observation_id = legal.observation_id AND (
                    (read_model.mobility_employer_label_key(legal.display_name) =
                         read_model.mobility_employer_label_key(registration.display_name)
                     AND read_model.mobility_registry_usage_name_matches(registration.observation_id, planned.display_name, true)
                     AND EXISTS (
                         -- Reports may share an organization row between differently labeled roles.
                         -- Employer-site snapshots can identify the publisher through its SIREN-checked notice.
                         SELECT FROM ingestion.position_observation AS position
                         JOIN ingestion.batch AS publication ON publication.id = position.batch_id
                         WHERE position.observation_id = $1 AND (position.batch_id, position.organization_key) =
                               (reported.batch_id, reported.source_entity_id)
                           AND read_model.mobility_employer_label_key(coalesce(
                               position.affiliation_organization_label,
                               CASE WHEN publication.source = 'employer-affiliation'
                                         AND publication.publication_scope <> '' AND publication.publication_mode = 'snapshot'
                                         AND reported.registry_identifiers = ARRAY['siren:' || registry.siren]
                                    THEN reported.display_name END
                           )) IN (read_model.mobility_employer_label_key(registration.usage_name),
                                  read_model.mobility_employer_label_key(legal.display_name))
                     ))
                    OR (legal.normalized_name = planned.normalized_name
                        AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, legal.display_name)
                        AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, reported.display_name)
                        AND EXISTS (
                            SELECT FROM ingestion.position_observation AS position
                            WHERE position.observation_id = $1 AND (position.batch_id, position.organization_key) =
                                  (reported.batch_id, reported.source_entity_id)
                              AND read_model.mobility_registry_usage_name_matches(
                                  registration.observation_id, position.affiliation_organization_label, true)
                        ))
                )
            ))
        )
    );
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
        SELECT opinion.*, report.person_id AS report_person, report.person_observation_id AS report_person_proof,
               report.organization_observation_id AS report_organization_proof, report.observation_id AS report_position_proof
        FROM knowledge.lobbying_mobility_leads($1) AS opinion
        JOIN ingestion.position_observation AS plan ON plan.observation_id = opinion.planned_role
        JOIN ingestion.organization_observation AS planned ON planned.observation_id = opinion.planned_company
        JOIN ingestion.organization_observation AS registration ON registration.observation_id = opinion.registry_organization_proof
        JOIN ingestion.batch AS plan_batch ON plan_batch.id = plan.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = plan.observation_id
        JOIN ingestion.document AS notice ON notice.id = coalesce(linked.document_id, plan_batch.document_id)
        JOIN ingestion.document AS roster ON roster.id = opinion.registry_document_id
        JOIN knowledge.dated_mobility_affiliation AS report ON report.person_name = opinion.normalized_name
            AND report.source <> plan_batch.source AND report.document_sha256 <> notice.sha256
        WHERE report.attested_on > greatest(opinion.opinion_date, opinion.cabinet_end)
          -- A usage name only opens a directory lookup until the legal denomination is attested.
          AND (opinion.legal_organization_observation_id IS NOT NULL
               OR (registration.normalized_name = opinion.company_name
                   AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, registration.display_name)))
          AND CASE
              WHEN report.professional_publication THEN
                  opinion.legal_organization_observation_id IS NOT NULL
                  AND report.source <> roster.source AND report.document_sha256 <> roster.sha256
                  AND CASE WHEN report.given_name = '' THEN
                      lower(btrim(report.family_name)) = lower(opinion.given_name || ' ' || opinion.family_name)
                  ELSE (lower(btrim(report.given_name)), lower(btrim(report.family_name))) =
                      (lower(opinion.given_name), lower(opinion.family_name)) END
                  AND knowledge.professional_mobility_title_matches(
                      report.normalized_title, plan.normalized_title, opinion.registry_title)
              ELSE knowledge.mobility_title_key(report.normalized_title) = opinion.proposed_title
          END
          AND read_model.mobility_report_employer_matches(report.observation_id, report.organization_observation_id,
              opinion.planned_company, opinion.legal_organization_observation_id)
          AND NOT read_model.documentary_exclusion_applies(opinion.canonical_id, report.person_id, '{}')
    ), offices AS (
        -- Keep the most recent signed office supporting the same attachment,
        -- person and registry role, and keep ties for the existing ambiguity checks.
        SELECT reports.*, dense_rank() OVER (
            PARTITION BY canonical_id, planned_role, registry_position_proof, report_position_proof,
                         legal_organization_observation_id
            ORDER BY cabinet_end DESC
        ) AS office_rank
        FROM reports
    ), ranked_reports AS (
        SELECT match.*, dense_rank() OVER (
            PARTITION BY match.canonical_id, match.planned_role, match.registry_position_proof
            ORDER BY match.report_person_proof, match.report_position_proof
        ) AS report_rank
        FROM offices AS match
        WHERE match.office_rank = 1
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

CREATE OR REPLACE FUNCTION knowledge.lobbying_employer_affiliation_candidates()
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
            (position.organization_id, batch.source, batch.revision)
        JOIN ingestion.organization_observation AS planned ON planned.observation_id = lead.planned_company
        JOIN ingestion.organization_observation AS registration ON registration.observation_id = lead.registry_organization_proof
        JOIN ingestion.organization_observation AS employer ON employer.observation_id = company.observation_id
            AND employer.batch_id = batch.id AND employer.registry_identifiers = ARRAY['siren:' || lead.siren]
        JOIN ingestion.public_observation_by_id(role.observation_id) AS affiliation ON (affiliation.id, affiliation.batch_id) =
            (role.observation_id, batch.id) AND affiliation.assertion_kind = 'declaration'
        JOIN ingestion.public_observation_by_id(person.observation_id) AS applicant ON (applicant.id, applicant.batch_id) =
            (person.observation_id, batch.id) AND applicant.assertion_kind = 'declaration'
        JOIN ingestion.public_observation_by_id(company.observation_id) AS publisher ON (publisher.id, publisher.batch_id) =
            (company.observation_id, batch.id) AND publisher.assertion_kind = 'declaration'
        JOIN ingestion.observation_document AS role_document ON role_document.observation_id = affiliation.id
        JOIN ingestion.observation_document AS organization_document ON organization_document.observation_id = publisher.id
        JOIN ingestion.document AS biography ON biography.id = role_document.document_id
        JOIN ingestion.document AS legal_notice ON legal_notice.id = organization_document.document_id
        WHERE lead.legal_organization_observation_id IS NOT NULL AND biography.id <> legal_notice.id
          AND CASE WHEN registration.normalized_name = lead.company_name
                       AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, registration.display_name)
              THEN company.normalized_name = lead.company_name
                   AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, employer.display_name)
              ELSE read_model.mobility_report_employer_matches(role.observation_id, employer.observation_id,
                       planned.observation_id, lead.legal_organization_observation_id)
          END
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

-- Apply the same label check when publishing an already confirmed proof.
CREATE OR REPLACE FUNCTION read_model.lobbying_mobility_proof_visible(
    link knowledge.lobbying_documented_identity_link, mobility knowledge.lobbying_mobility_decision_evidence)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN knowledge.lobbying_recent_mobility_intent_is_current(
        link.former_position_observation_id, mobility.planned_position_observation_id,
        mobility.planned_organization_observation_id)
    AND NOT EXISTS (
        SELECT FROM unnest(ARRAY[link.canonical_observation_id, link.alias_observation_id,
            link.publisher_person_observation_id, link.publisher_organization_observation_id,
            link.registry_organization_observation_id, link.publisher_position_observation_id,
            link.registry_position_observation_id, link.former_position_observation_id,
            mobility.legal_organization_observation_id]) AS piece(id)
        WHERE NOT EXISTS (
            SELECT FROM ingestion.public_observation AS current
            JOIN ingestion.batch AS batch ON batch.id = current.batch_id
            WHERE current.id = piece.id AND read_model.career_edition_is_current(batch.source, batch.revision)
        )
    )
    AND EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence AS appointment
        WHERE (appointment.claim_observation_id, appointment.decision_observation_id, appointment.canonical_id) =
              (link.former_position_observation_id, link.cabinet_decision_observation_id, link.canonical_id)
          AND read_model.search_identity_is_current(appointment.alias_id)
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer
              WHERE issuer.observation_id = appointment.decision_observation_id
          )
    )
    AND EXISTS (
        SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS registry
        WHERE (registry.canonical_observation_id, registry.alias_observation_id, registry.siren) =
              (mobility.legal_organization_observation_id, link.registry_organization_observation_id, link.siren)
    )
    AND CASE WHEN link.registry_role_kind = 'registered_management' THEN EXISTS (
        SELECT FROM ingestion.relationship_observation AS grouping
        JOIN ingestion.position_observation AS former ON former.observation_id = link.former_position_observation_id
            AND former.batch_id = grouping.batch_id
        JOIN ingestion.public_observation_by_id(grouping.observation_id) AS proof
            ON proof.assertion_kind = 'official_record' AND proof.batch_id = grouping.batch_id
        WHERE grouping.observation_id = mobility.branch_relationship_observation_id
          AND grouping.relationship_type = 'PART_OF'
    ) ELSE mobility.branch_relationship_observation_id IS NULL
        AND EXISTS (
            SELECT FROM ingestion.organization_observation AS planned
            JOIN ingestion.organization_observation AS registration
                ON registration.observation_id = link.registry_organization_observation_id
            WHERE planned.observation_id = mobility.planned_organization_observation_id
              AND ((planned.normalized_name = registration.normalized_name
                    AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, registration.display_name))
                   OR read_model.mobility_registry_usage_name_matches(registration.observation_id, planned.display_name, true))
        )
        AND read_model.mobility_report_employer_matches(link.publisher_position_observation_id, link.publisher_organization_observation_id,
            mobility.planned_organization_observation_id, mobility.legal_organization_observation_id) END;
END;
$$;

DELETE FROM knowledge.lobbying_report_projection_state WHERE singleton;

-- Existing published plans can now request an Annuaire check. This migration
-- changes lookup priority without attributing the request to an earlier event.
WITH applicants AS MATERIALIZED (
    SELECT DISTINCT opinion.canonical_id
    FROM knowledge.lobbying_mobility_opinions() AS opinion
    JOIN ingestion.organization_observation AS planned ON planned.observation_id = opinion.planned_company
    WHERE EXISTS (
        SELECT FROM ingestion.organization_observation AS registration
        WHERE registration.organization_kind = 'registered_interest_organization'
          AND registration.usage_name IS NOT NULL
          AND read_model.mobility_employer_label_key(registration.usage_name) =
              read_model.mobility_employer_label_key(planned.display_name)
    )
), missing_units AS (
    SELECT lead.siren, max(lead.registry_document_id) AS input_revision
    FROM applicants
    CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.canonical_id) AS lead
    JOIN ingestion.organization_observation AS planned ON planned.observation_id = lead.planned_company
    JOIN ingestion.organization_observation AS registration ON registration.observation_id = lead.registry_organization_proof
    WHERE lead.legal_organization_observation_id IS NULL
      AND NOT (planned.normalized_name = registration.normalized_name
               AND read_model.mobility_employer_terminal_plus_matches(planned.display_name, registration.display_name))
      AND read_model.mobility_registry_usage_name_matches(registration.observation_id, planned.display_name, true)
      AND NOT EXISTS (
          SELECT FROM ingestion.source_scope AS scope
          JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
              (scope.source, scope.scope, scope.revision)
          JOIN ingestion.legal_unit_observation AS checked
              ON (checked.batch_id, checked.siren) = (batch.id, lead.siren) AND checked.outcome = 'checked'
          WHERE (scope.source, scope.scope) = ('entreprises', lead.siren)
      )
    GROUP BY lead.siren
)
INSERT INTO knowledge.enrichment_request AS request (kind, request_key, input_revision, priority)
SELECT 'entreprises', siren, input_revision, 90 FROM missing_units ORDER BY siren
ON CONFLICT (kind, request_key) DO UPDATE SET
    priority = GREATEST(request.priority, EXCLUDED.priority),
    input_revision = GREATEST(request.input_revision, EXCLUDED.input_revision),
    next_attempt_at = LEAST(request.next_attempt_at, EXCLUDED.next_attempt_at),
    admission_event_id = NULL, attempts = 0, outcome = NULL
WHERE (request.priority < EXCLUDED.priority OR request.next_attempt_at IS NULL) AND request.lease_token IS NULL
  AND request.documentary_input IS NULL AND request.outcome IS DISTINCT FROM 'withdrawn';
