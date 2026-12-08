ALTER TABLE ingestion.organization_observation
    ADD COLUMN acronym text CHECK (acronym ~ '^[A-Z][A-Z0-9]{1,11}$');

ALTER TABLE ingestion.position_observation
    ADD COLUMN affiliation_organization_label text CHECK (
        affiliation_organization_label IS NULL OR affiliation_identity_role IS NOT DISTINCT FROM 'mention');

CREATE INDEX organization_observation_acronym_idx ON ingestion.organization_observation (acronym)
WHERE acronym IS NOT NULL;

-- A report can use the employer's abbreviation only when the opinion and the
-- verified legal unit attest both the same legal name and the same abbreviation.
CREATE FUNCTION read_model.mobility_report_employer_matches(
    reported_position bigint, reported_organization bigint, planned_organization bigint, legal_organization bigint)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS reported
        JOIN ingestion.organization_observation AS planned ON planned.observation_id = $3
        LEFT JOIN ingestion.organization_observation AS legal ON legal.observation_id = $4
        WHERE reported.observation_id = $2 AND (
            reported.normalized_name = planned.normalized_name
            OR (legal.organization_kind = 'legal_unit' AND legal.normalized_name = planned.normalized_name
                AND legal.acronym = planned.acronym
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
        FROM knowledge.lobbying_mobility_leads() AS opinion
        JOIN ingestion.position_observation AS plan ON plan.observation_id = opinion.planned_role
        JOIN ingestion.batch AS plan_batch ON plan_batch.id = plan.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = plan.observation_id
        JOIN ingestion.document AS notice ON notice.id = coalesce(linked.document_id, plan_batch.document_id)
        JOIN knowledge.dated_institutional_affiliation AS report ON report.person_name = opinion.normalized_name
            AND report.source <> plan_batch.source AND report.document_sha256 <> notice.sha256
        WHERE ($1 IS NULL OR opinion.canonical_id = $1)
          AND report.attested_on > greatest(opinion.opinion_date, opinion.cabinet_end)
          AND knowledge.mobility_title_key(report.normalized_title) = opinion.proposed_title
          AND read_model.mobility_report_employer_matches(report.observation_id, report.organization_observation_id,
              opinion.planned_company, opinion.legal_organization_observation_id)
          AND NOT read_model.documentary_exclusion_applies(opinion.canonical_id, report.person_id, '{}')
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
        AND read_model.mobility_report_employer_matches(link.publisher_position_observation_id, link.publisher_organization_observation_id,
            mobility.planned_organization_observation_id, mobility.legal_organization_observation_id) END;
END;
$$;

-- Editions read before the acronym was retained can provide the missing proof
-- without a manually selected person or company.
CREATE TEMP TABLE mobility_acronym_recheck ON COMMIT DROP AS
SELECT DISTINCT batch.publication_scope, lead.siren,
       legal.observation_id IS NOT NULL AND legal.acronym IS NULL AS needs_legal_unit
FROM knowledge.lobbying_mobility_leads() AS lead
JOIN ingestion.organization_observation AS planned ON planned.observation_id = lead.planned_company
JOIN ingestion.batch AS batch ON batch.id = planned.batch_id
JOIN ingestion.document AS opinion ON opinion.id = batch.document_id
LEFT JOIN ingestion.organization_observation AS legal ON legal.observation_id = lead.legal_organization_observation_id
WHERE opinion.version LIKE 'rules:21:%'
  AND planned.original_type IN ('société', 'société anonyme', 'société par actions simplifiée');

UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
WHERE request.kind = 'hatvp-mobility-opinions' AND request.outcome = 'documented'
  AND request.lease_token IS NULL AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND EXISTS (SELECT FROM mobility_acronym_recheck AS lead WHERE lead.publication_scope = request.request_key);

UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
WHERE request.kind = 'entreprises' AND request.outcome = 'checked'
  AND request.lease_token IS NULL AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND EXISTS (SELECT FROM mobility_acronym_recheck AS lead WHERE (lead.siren, lead.needs_legal_unit) = (request.request_key, true));
