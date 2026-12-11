CREATE OR REPLACE FUNCTION knowledge.lobbying_mobility_opinions(canonical uuid DEFAULT NULL)
RETURNS TABLE (
    canonical_id uuid, canonical_proof bigint, normalized_name text, given_name text, family_name text,
    former_proof bigint, cabinet_end date, appointment_proof bigint, opinion_date date,
    planned_role bigint, plan_key text, planned_company bigint, company_name text, proposed_title text
)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH verified_opinions AS MATERIALIZED (
        SELECT claimant.entity_id AS canonical_id, claimant.observation_id AS canonical_proof,
               claimant.normalized_name, btrim(applicant.given_name) AS given_name,
               btrim(applicant.family_name) AS family_name, former.observation_id AS former_proof,
               former.effective_to AS cabinet_end, decision.observation_id AS appointment_proof,
               claim.observed_on AS opinion_date, planned.observation_id AS planned_role,
               proposal.external_id AS plan_key, company.observation_id AS planned_company, company.normalized_name AS company_name,
               knowledge.mobility_title_key(planned.normalized_title) AS proposed_title, appointee.entity_id AS subject_id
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
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer WHERE issuer.observation_id = decision.observation_id
          )
          AND btrim(applicant.given_name) <> '' AND btrim(applicant.family_name) <> ''
          AND knowledge.lobbying_recent_mobility_intent_is_current(
              former.observation_id, planned.observation_id, company.observation_id)
    ), pairs AS MATERIALIZED (
        SELECT DISTINCT canonical_id, subject_id FROM verified_opinions
    ), eligible AS MATERIALIZED (
        SELECT pair.*
        FROM pairs AS pair
        WHERE CASE WHEN EXISTS (
            SELECT FROM knowledge.identity_publication_link AS projected
            JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
            WHERE (projected.canonical_id, projected.alias_id, projected.method) =
                (pair.canonical_id, pair.subject_id, 'nominal_document')
              AND adapter.proof_view IS NOT NULL
              AND coalesce(adapter.independent_proof_view, adapter.proof_view) =
                  'read_model.nominal_identity_publication_proof'::regclass
        ) THEN
            -- The registered independent proof is the nominal evidence already read above.
            -- Keep the common exclusion, competing identity and cycle checks.
            NOT read_model.identity_link_excluded(pair.canonical_id, pair.subject_id)
            AND read_model.identity_link_allows_publication(pair.canonical_id, pair.subject_id, true)
        ELSE read_model.cabinet_appointment_anchor(pair.subject_id) = pair.canonical_id
        END
    )
    SELECT opinion.canonical_id, opinion.canonical_proof, opinion.normalized_name, opinion.given_name, opinion.family_name,
           opinion.former_proof, opinion.cabinet_end, opinion.appointment_proof, opinion.opinion_date,
           opinion.planned_role, opinion.plan_key, opinion.planned_company, opinion.company_name, opinion.proposed_title
    FROM verified_opinions AS opinion
    JOIN eligible USING (canonical_id, subject_id);
$$;
