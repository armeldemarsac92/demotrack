-- A report can require all roster candidates for one applicant. Apply the scope
-- when reading the opinions, before matching and ranking the supporting rows.
CREATE FUNCTION knowledge.lobbying_mobility_leads(canonical uuid)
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

CREATE OR REPLACE FUNCTION knowledge.lobbying_mobility_leads()
RETURNS TABLE (
    canonical_id uuid, canonical_proof bigint, normalized_name text, given_name text, family_name text,
    former_proof bigint, cabinet_end date, appointment_proof bigint, opinion_date date,
    planned_role bigint, plan_key text, planned_company bigint, company_name text, proposed_title text,
    registry_person uuid, registry_person_proof bigint, registry_organization uuid, registry_organization_proof bigint,
    registry_position_proof bigint, siren text, employer_name text, registry_title text, website_origin text,
    registry_document_id bigint, legal_organization_observation_id bigint
)
LANGUAGE sql STABLE AS $$
    SELECT * FROM knowledge.lobbying_mobility_leads(NULL::uuid);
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
        JOIN ingestion.batch AS plan_batch ON plan_batch.id = plan.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = plan.observation_id
        JOIN ingestion.document AS notice ON notice.id = coalesce(linked.document_id, plan_batch.document_id)
        JOIN ingestion.document AS roster ON roster.id = opinion.registry_document_id
        JOIN knowledge.dated_mobility_affiliation AS report ON report.person_name = opinion.normalized_name
            AND report.source <> plan_batch.source AND report.document_sha256 <> notice.sha256
        WHERE report.attested_on > greatest(opinion.opinion_date, opinion.cabinet_end)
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


-- Use the same evidence providers for a changed applicant and for complete rebuilds.
CREATE FUNCTION knowledge.lobbying_mobility_report_candidates(canonical uuid DEFAULT NULL)
RETURNS TABLE (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql STABLE AS $$
    SELECT recent.*, NULL::bigint AS branch_relationship_observation_id
    FROM knowledge.lobbying_recent_mobility_candidates($1) AS recent
    UNION ALL
    SELECT * FROM knowledge.lobbying_branch_management_candidates($1);
$$;

CREATE OR REPLACE VIEW knowledge.lobbying_documented_candidate AS
WITH attested AS MATERIALIZED (
    SELECT lead.proof FROM knowledge.lobbying_attested_employment_leads() AS lead
    WHERE (lead.proof).publisher_organization_observation_id IS NOT NULL
), reports AS MATERIALIZED (
    SELECT * FROM knowledge.lobbying_mobility_report_candidates()
), fallback AS MATERIALIZED (
    SELECT ROW(previous.*)::knowledge.lobbying_documented_identity_link AS proof,
           NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id
    FROM (
        SELECT * FROM knowledge.lobbying_documented_association_candidates()
        UNION
        SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
    ) AS previous
    WHERE read_model.lobbying_documented_proof_visible(ROW(previous.*)::knowledge.lobbying_documented_identity_link)
    UNION ALL
    SELECT * FROM reports
    UNION ALL
    SELECT employer.*, NULL::bigint FROM knowledge.lobbying_employer_affiliation_candidates() AS employer
    WHERE NOT EXISTS (
        SELECT FROM reports AS report
        WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
              (employer.planned_position_observation_id, (employer.proof).registry_position_observation_id)
    )
), evidence AS MATERIALIZED (
    SELECT attested.proof, NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id,
           true AS attested_employment
    FROM attested
    UNION ALL
    SELECT fallback.*, false AS attested_employment FROM fallback
    -- Keep independent contenders and the report or employer alias. Replace only
    -- the fallback for the same applicant, signed appointment and named roster row.
    WHERE NOT EXISTS (
        SELECT FROM attested AS exact
        WHERE ((exact.proof).canonical_id, (exact.proof).alias_id, (exact.proof).cabinet_decision_observation_id,
               (exact.proof).registry_position_observation_id) =
              ((fallback.proof).canonical_id, (fallback.proof).alias_id, (fallback.proof).cabinet_decision_observation_id,
               (fallback.proof).registry_position_observation_id)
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
       candidate.legal_organization_observation_id, candidate.branch_relationship_observation_id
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
             companion.attested_employment OR (
                 companion.planned_position_observation_id = candidate.planned_position_observation_id AND
                 companion.branch_relationship_observation_id IS NOT DISTINCT FROM candidate.branch_relationship_observation_id AND
                 ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
                 ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
             )
         ))
   );
