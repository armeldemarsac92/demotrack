ALTER TABLE ingestion.position_observation
    ADD COLUMN affiliation_hearing_on date CHECK (
        affiliation_hearing_on IS NULL OR affiliation_identity_role IS NOT DISTINCT FROM 'mention'
    );

-- A structured, dated mention can corroborate an affiliation independently of the
-- mobility opinion. The deposit date alone does not date the hearing.
CREATE VIEW knowledge.dated_institutional_affiliation AS
SELECT proof.observation_id, proof.person_id, proof.person_observation_id, proof.organization_observation_id,
       proof.source, proof.document_sha256, proof.person_name, proof.organization_name, proof.normalized_title,
       date.attested_on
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
  AND role.position_kind = 'institutional_relations' AND role.temporal_status = 'unknown'
  AND role.effective_from IS NULL AND role.effective_to IS NULL
  AND (title.source_record_id, named.source_record_id, employer.source_record_id) =
      (proof.publication_scope, proof.publication_scope, proof.publication_scope)
  AND named.assertion_kind = 'official_record' AND employer.assertion_kind = 'official_record'
  AND named.observed_on = proof.observed_on AND employer.observed_on = proof.observed_on
  AND date.attested_on IS NOT NULL;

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
        JOIN knowledge.dated_institutional_affiliation AS report
            ON (report.person_name, report.organization_name) = (opinion.normalized_name, opinion.company_name)
            AND report.source <> plan_batch.source AND report.document_sha256 <> notice.sha256
        WHERE ($1 IS NULL OR opinion.canonical_id = $1)
          AND report.attested_on > greatest(opinion.opinion_date, opinion.cabinet_end)
          AND NOT read_model.documentary_exclusion_applies(opinion.canonical_id, report.person_id, '{}')
          AND knowledge.mobility_title_key(report.normalized_title) = opinion.proposed_title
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
