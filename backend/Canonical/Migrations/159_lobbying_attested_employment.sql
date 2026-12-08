-- A public mobility opinion can document an employment already held by its applicant.
-- Reuse the same qualification for discovery and for the archived proof's exact employment row.
CREATE FUNCTION knowledge.lobbying_attested_employment_leads(employment_id bigint DEFAULT NULL)
RETURNS TABLE (proof knowledge.lobbying_documented_identity_link, registry_document_id bigint)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH opinions AS MATERIALIZED (
        SELECT assignment.person_id AS canonical_id, applicant.observation_id AS canonical_proof,
               applicant.normalized_name, lower(btrim(applicant.given_name)) AS given_name,
               lower(btrim(applicant.family_name)) AS family_name, former.observation_id AS former_proof,
               decision.observation_id AS appointment_proof, employment.observation_id AS employment_proof,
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
      AND NOT read_model.documentary_exclusion_applies(found.canonical_id, found.registry_person, '{}');
$$;

CREATE FUNCTION read_model.lobbying_attested_employment_proof_visible(link knowledge.lobbying_documented_identity_link)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.lobbying_attested_employment_leads(link.publisher_position_observation_id) AS current
        WHERE current.proof = link
    );
$$;

CREATE OR REPLACE VIEW knowledge.lobbying_documented_candidate AS
WITH attested AS MATERIALIZED (
    SELECT lead.proof FROM knowledge.lobbying_attested_employment_leads() AS lead
    WHERE (lead.proof).publisher_organization_observation_id IS NOT NULL
), reports AS MATERIALIZED (
    SELECT * FROM knowledge.lobbying_recent_mobility_candidates()
), fallback AS MATERIALIZED (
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
), evidence AS MATERIALIZED (
    SELECT attested.proof, NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, true AS attested_employment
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
             companion.attested_employment OR (
                 companion.planned_position_observation_id = candidate.planned_position_observation_id AND
                 ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
                 ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
             )
         ))
   );

-- Dispatch by the immutable publisher role. A withdrawn HATVP row still takes the
-- attested-employment branch and therefore cannot fall back to another proof family.
CREATE FUNCTION knowledge.is_lobbying_attested_employment(position_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.position_observation AS role
        JOIN ingestion.batch AS batch ON batch.id = role.batch_id
        WHERE role.observation_id = position_id AND batch.source = 'hatvp-mobility-opinions'
          AND role.position_kind = 'professional_affiliation' AND role.temporal_status = 'observed_current'
    );
$$;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT link.* FROM knowledge.lobbying_documented_identity_link AS link
JOIN knowledge.identity_candidate AS decision
    ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
       (link.canonical_observation_id, link.alias_observation_id, link.canonical_id, link.alias_id)
JOIN LATERAL (
    SELECT event.id, event.current_state
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
          (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version)
    ORDER BY event.id DESC LIMIT 1
) AS transition ON transition.current_state = 'confirmed'
JOIN knowledge.lobbying_documented_decision_evidence AS evidence
    ON evidence.transition_id = transition.id AND evidence.proof = link
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
  AND decision.state = 'confirmed' AND decision.reference_id = 'siren:' || link.siren
  AND CASE
      WHEN knowledge.is_lobbying_attested_employment(link.publisher_position_observation_id)
          THEN mobility.transition_id IS NULL AND read_model.lobbying_attested_employment_proof_visible(link)
      WHEN mobility.transition_id IS NULL THEN read_model.lobbying_documented_proof_visible(link)
      ELSE read_model.lobbying_mobility_proof_visible(link, mobility)
  END;

CREATE OR REPLACE FUNCTION read_model.has_complete_cabinet_identity_proof(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    proof knowledge.lobbying_documented_identity_link;
    cabinet_subject uuid;
BEGIN
    SELECT link.* INTO proof
    FROM read_model.lobbying_documented_identity_proof AS link
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias) AND link.cabinet_decision_observation_id IS NOT NULL;
    IF NOT FOUND OR read_model.identity_link_excluded(canonical, alias) THEN
        RETURN false;
    END IF;

    -- The public proof view has already rechecked the signed appointment on the
    -- former cabinet position. That act can substantiate this fact independently.
    IF knowledge.is_lobbying_attested_employment(proof.publisher_position_observation_id) THEN
        RETURN true;
    END IF;

    SELECT decision.subject_id INTO cabinet_subject
    FROM read_model.nominal_decision AS decision WHERE decision.observation_id = proof.cabinet_decision_observation_id;
    IF read_model.cabinet_appointment_anchor(cabinet_subject) IS DISTINCT FROM canonical THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT FROM knowledge.identity_evidence AS publisher
        WHERE (publisher.observation_id, publisher.entity_id) = (proof.publisher_person_observation_id, canonical)
    ) OR EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS companion
        JOIN knowledge.position AS registry ON registry.observation_id = companion.registry_position_observation_id
        WHERE companion.canonical_id = canonical AND companion.alias_id <> alias
          AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
          AND companion.registry_position_observation_id = proof.registry_position_observation_id
          AND registry.person_id IN (alias, companion.alias_id)
          AND NOT read_model.identity_link_excluded(companion.canonical_id, companion.alias_id)
    );
END;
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
    (3, CASE WHEN publisher_batch.source = 'hatvp-mobility-opinions' THEN 'cabinet_mobility_employment'
             WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_role'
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
    (11, 'appointment_issuer', CASE WHEN recent.legal_organization_observation_id IS NOT NULL OR publisher_batch.source = 'hatvp-mobility-opinions'
                                   THEN proof.cabinet_decision_observation_id END)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;
