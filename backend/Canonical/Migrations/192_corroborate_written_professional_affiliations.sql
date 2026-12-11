-- Compare the remit reported independently with the remit declared in the
-- roster, without rewriting the prospective HATVP title or the published role.
CREATE FUNCTION knowledge.professional_registry_title_key(title text)
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT CASE WHEN normalized ~ '^vice president .+' THEN
        regexp_replace(regexp_replace(normalized, '^vice president charge (de|des|du) ', 'vice president '),
                       ' et (de|des|du) ', ' et ', 'g')
        ELSE normalized END
    FROM (SELECT regexp_replace(knowledge.mobility_title_key(title), '^vp( |$)', 'vice president\1') AS normalized) AS label;
$$;

CREATE FUNCTION knowledge.professional_mobility_title_matches(
    publication text, proposed text, registry text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT publication = proposed
       OR (publication <> '' AND registry <> ''
           AND knowledge.professional_registry_title_key(publication) =
               knowledge.professional_registry_title_key(registry));
$$;

-- A publication may be a single scoped document as well as an attachment.
-- All three observations must still attest the same dated publication.
CREATE OR REPLACE VIEW knowledge.dated_mobility_affiliation AS
SELECT report.*, false AS professional_publication, NULL::text AS given_name, NULL::text AS family_name
FROM knowledge.dated_institutional_affiliation AS report
UNION ALL
SELECT role.observation_id, position.person_id, person.observation_id, organization.observation_id,
       batch.source, attachment.sha256, person.normalized_name, organization.normalized_name,
       role.normalized_title, role.source_published_on, true, person.given_name, person.family_name
FROM ingestion.position_observation AS role
JOIN read_model.projected_position AS position ON position.observation_id = role.observation_id
JOIN ingestion.batch AS batch ON batch.id = role.batch_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
    (batch.id, role.person_key)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id) =
    (batch.id, role.organization_key)
LEFT JOIN ingestion.observation_document AS linked_role ON linked_role.observation_id = role.observation_id
LEFT JOIN ingestion.observation_document AS linked_person ON linked_person.observation_id = person.observation_id
LEFT JOIN ingestion.observation_document AS linked_organization ON linked_organization.observation_id = organization.observation_id
JOIN ingestion.document AS attachment ON (attachment.id, attachment.source, attachment.published_on) =
    (coalesce(linked_role.document_id, batch.document_id), batch.source, role.source_published_on)
    AND attachment.id = coalesce(linked_person.document_id, batch.document_id)
    AND attachment.id = coalesce(linked_organization.document_id, batch.document_id)
JOIN ingestion.public_observation_by_id(role.observation_id) AS stated ON
    (stated.batch_id, stated.source_record_id, stated.observed_on) = (batch.id, batch.publication_scope, attachment.published_on)
    AND stated.assertion_kind = 'declaration'
JOIN ingestion.public_observation_by_id(person.observation_id) AS named ON
    (named.batch_id, named.source_record_id, named.observed_on, named.locator) =
    (batch.id, stated.source_record_id, stated.observed_on, stated.locator)
    AND named.assertion_kind = 'declaration'
JOIN ingestion.public_observation_by_id(organization.observation_id) AS employer ON
    (employer.batch_id, employer.source_record_id, employer.observed_on) =
    (batch.id, stated.source_record_id, stated.observed_on)
    AND employer.assertion_kind = 'declaration'
WHERE batch.publication_scope <> '' AND batch.publication_mode = 'snapshot'
  AND role.affiliation_identity_role = 'mention' AND role.affiliation_hearing_on IS NULL
  AND role.position_kind IN ('institutional_relations', 'professional_affiliation')
  AND NOT role.temporal_conflict
  AND role.effective_from IS NULL AND role.effective_to IS NULL
  AND role.affiliation_organization_label = organization.display_name
  AND role.normalized_title <> '' AND person.family_name <> ''
  AND (
      (role.temporal_status = 'observed_current' AND person.given_name <> ''
       AND attachment.url ~* '^https://[^/?#]+/[^?#]+\.pdf$')
      OR (
          role.temporal_status IN ('unknown', 'observed_current')
          AND attachment.external_id = batch.publication_scope
          AND attachment.url ~ '^https://[^/?#[:space:]]+([/?#][^[:space:]]*)?$'
          AND EXISTS (
              SELECT FROM ingestion.document AS edition
              WHERE edition.id = batch.document_id
                AND (edition.source, edition.external_id, edition.published_on, edition.url, edition.sha256) =
                    (attachment.source, attachment.external_id, attachment.published_on, attachment.url, attachment.sha256)
          )
      )
  )
  AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision);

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
        FROM knowledge.lobbying_mobility_leads() AS opinion
        JOIN ingestion.position_observation AS plan ON plan.observation_id = opinion.planned_role
        JOIN ingestion.batch AS plan_batch ON plan_batch.id = plan.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = plan.observation_id
        JOIN ingestion.document AS notice ON notice.id = coalesce(linked.document_id, plan_batch.document_id)
        JOIN ingestion.document AS roster ON roster.id = opinion.registry_document_id
        JOIN knowledge.dated_mobility_affiliation AS report ON report.person_name = opinion.normalized_name
            AND report.source <> plan_batch.source AND report.document_sha256 <> notice.sha256
        WHERE ($1 IS NULL OR opinion.canonical_id = $1)
          AND report.attested_on > greatest(opinion.opinion_date, opinion.cabinet_end)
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

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
LEFT JOIN ingestion.position_observation AS publisher_role ON publisher_role.observation_id = proof.publisher_position_observation_id
LEFT JOIN ingestion.batch AS publisher_batch ON publisher_batch.id = publisher_role.batch_id
LEFT JOIN ingestion.observation AS publisher_evidence ON publisher_evidence.id = publisher_role.observation_id
CROSS JOIN LATERAL (
    SELECT proof.cabinet_decision_observation_id IS NOT NULL
       AND publisher_role.affiliation_identity_role = 'mention'
       AND publisher_role.temporal_status IN ('unknown', 'observed_current')
       AND publisher_evidence.assertion_kind = 'declaration' AS professional
) AS publication
LEFT JOIN LATERAL (
    SELECT mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id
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
    (3, CASE WHEN publisher_batch.source = 'hatvp-mobility-opinions' THEN 'cabinet_mobility_employment'
             WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_role'
             WHEN publication.professional THEN 'cabinet_publication_role'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_report_role' ELSE 'publisher_management' END, proof.publisher_position_observation_id),
    (4, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_organization'
             WHEN publication.professional THEN 'cabinet_publication_organization'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_organization'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_registry_siren' ELSE 'publisher_siren' END, proof.publisher_organization_observation_id),
    (5, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_actor'
             WHEN publication.professional THEN 'cabinet_publication_actor'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_actor'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_mobility_opinion' ELSE 'publisher_biography' END, proof.publisher_person_observation_id),
    (6, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'former_ministerial_cabinet'
             WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id),
    (9, 'appointment', proof.cabinet_decision_observation_id),
    (10, 'cabinet_registry_siren', recent.legal_organization_observation_id),
    (11, 'appointment_issuer', CASE WHEN recent.legal_organization_observation_id IS NOT NULL OR publisher_batch.source = 'hatvp-mobility-opinions'
                                   THEN proof.cabinet_decision_observation_id END),
    (12, 'documented_organization_branch', recent.branch_relationship_observation_id)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;

-- Revisit newly eligible and previously selected reports on the next ordinary appointment recheck.
UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
WHERE NOT claim.pending AND claim.observation_id IN (
    SELECT (candidate.proof).former_position_observation_id
    FROM knowledge.lobbying_recent_mobility_candidates() AS candidate
    UNION
    SELECT proof.former_position_observation_id
    FROM read_model.lobbying_documented_identity_proof AS proof
    JOIN ingestion.position_observation AS publisher ON publisher.observation_id = proof.publisher_position_observation_id
    WHERE proof.cabinet_decision_observation_id IS NOT NULL AND publisher.affiliation_identity_role = 'mention'
);
