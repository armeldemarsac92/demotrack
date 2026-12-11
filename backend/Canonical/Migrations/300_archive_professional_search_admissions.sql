-- Serialize request reconciliation with the same documentary resolution lock.
SELECT pg_advisory_xact_lock(501794120947239668);

-- The extra observation IDs identify the nominal decision underlying each eligible lead.
-- Keep them separate from the provider input, whose proof arrays determine the existing hash.
CREATE TYPE knowledge.professional_affiliation_search_input AS (
    person_request_key text, siren text, given_name text, family_name text, employer_name text,
    after_on date, registry_document_id bigint, proofs bigint[],
    canonical_id uuid, former_proof bigint, appointment_proof bigint, premise_observation_ids bigint[]
);

CREATE FUNCTION knowledge.collaborator_affiliation_search_inputs(
    candidates knowledge.lobbying_documented_candidate[], applicants uuid[])
RETURNS SETOF knowledge.professional_affiliation_search_input
LANGUAGE sql STABLE AS $$
WITH candidates AS MATERIALIZED (
    SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, siren, competition_scope,
           registry_organization_observation_id, registry_position_observation_id, former_position_observation_id,
           publisher_position_observation_id, planned_position_observation_id, planned_organization_observation_id,
           legal_organization_observation_id
    FROM unnest($1)
), evidence AS (
    -- Decide from current evidence even when the previous identity transition is still projected.
    SELECT candidate.canonical_id, candidate.alias_id, candidate.alias_observation_id, candidate.siren,
           candidate.registry_organization_observation_id, candidate.registry_position_observation_id,
           candidate.former_position_observation_id, candidate.publisher_position_observation_id,
           candidate.planned_position_observation_id, candidate.planned_organization_observation_id,
           candidate.legal_organization_observation_id
    FROM candidates AS candidate
    WHERE NOT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version) =
              (candidate.canonical_observation_id, candidate.alias_observation_id, 'documented_lobbying_career', 1)
          AND decision.state IN ('ambiguous', 'contradicted')
    ) AND NOT EXISTS (
        SELECT FROM candidates AS other
        WHERE (other.alias_id = candidate.alias_id AND other.canonical_id <> candidate.canonical_id)
           OR (other.canonical_id = candidate.canonical_id AND other.alias_id <> candidate.alias_id
               AND other.competition_scope = candidate.competition_scope)
           OR other.canonical_id = candidate.alias_id OR other.alias_id = candidate.canonical_id
    )
), leads AS (
    SELECT * FROM knowledge.lobbying_mobility_leads()
    WHERE $2 IS NULL
    UNION ALL
    SELECT lead.*
    FROM (
        SELECT DISTINCT scope.id FROM unnest($2) AS scope(id)
        WHERE scope.id IS NOT NULL
    ) AS applicant
    CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicant.id) AS lead
)
SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex') AS person_request_key,
       lead.siren, lead.given_name, lead.family_name, lead.employer_name, cutoff.after_on, lead.registry_document_id,
       ARRAY[lead.former_proof, lead.planned_role, lead.registry_position_proof,
             lead.legal_organization_observation_id] AS proofs,
       lead.canonical_id, lead.former_proof, lead.appointment_proof,
       ARRAY[lead.former_proof, lead.appointment_proof, NULL::bigint]
FROM leads AS lead
JOIN ingestion.position_observation AS plan ON plan.observation_id = lead.planned_role
JOIN ingestion.batch AS plan_batch ON plan_batch.id = plan.batch_id
LEFT JOIN ingestion.observation_document AS linked_plan ON linked_plan.observation_id = lead.planned_role
JOIN ingestion.document AS notice ON notice.id = coalesce(linked_plan.document_id, plan_batch.document_id)
JOIN ingestion.document AS registry ON registry.id = lead.registry_document_id
CROSS JOIN LATERAL (VALUES (greatest(lead.opinion_date, lead.cabinet_end))) AS cutoff(after_on)
WHERE lead.legal_organization_observation_id IS NOT NULL
  AND NOT read_model.documentary_exclusion_applies(lead.canonical_id, lead.registry_person, '{}')
  AND NOT EXISTS (
      SELECT FROM evidence AS known
      JOIN ingestion.position_observation AS role ON role.observation_id = known.publisher_position_observation_id
      JOIN ingestion.observation AS publication ON publication.id = role.observation_id
      JOIN ingestion.batch AS published ON published.id = role.batch_id
      LEFT JOIN ingestion.observation_document AS linked_role ON linked_role.observation_id = role.observation_id
      JOIN ingestion.document AS attestation ON attestation.id = coalesce(linked_role.document_id, published.document_id)
      WHERE (known.canonical_id, known.alias_id, known.alias_observation_id, known.siren,
             known.registry_organization_observation_id, known.registry_position_observation_id) =
            (lead.canonical_id, lead.registry_person, lead.registry_person_proof, lead.siren,
             lead.registry_organization_proof, lead.registry_position_proof)
        AND CASE WHEN published.source = 'employer-affiliation' THEN
            publication.observed_on > cutoff.after_on
            AND (role.effective_from IS NULL OR role.effective_from > cutoff.after_on)
        ELSE coalesce(role.affiliation_hearing_on, role.source_published_on, publication.observed_on) > cutoff.after_on
        END
        AND published.source <> registry.source AND attestation.sha256 <> registry.sha256
        AND attestation.sha256 <> notice.sha256
        AND CASE WHEN known.planned_position_observation_id IS NULL THEN
            known.former_position_observation_id = lead.former_proof
        ELSE published.source <> plan_batch.source
            AND (known.planned_position_observation_id, known.planned_organization_observation_id,
                 known.legal_organization_observation_id) =
                (lead.planned_role, lead.planned_company, lead.legal_organization_observation_id)
        END
  );
$$;

CREATE FUNCTION knowledge.lobbying_branch_affiliation_search_inputs(applicants uuid[])
RETURNS SETOF knowledge.professional_affiliation_search_input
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
                 lead.registry_person_proof, lead.registry_organization_proof, lead.registry_position_proof],
           lead.canonical_id, lead.former_proof, lead.appointment_proof,
           ARRAY[lead.former_proof, lead.appointment_proof, legal.observation_id]
    FROM branches AS lead
    CROSS JOIN LATERAL knowledge.lobbying_branch_management_legal_proofs(
        lead.registry_organization, lead.registry_organization_proof, lead.siren, lead.company_name) AS legal
    WHERE NOT EXISTS (
        SELECT FROM knowledge.lobbying_branch_management_hearings(ROW(lead.*)::knowledge.lobbying_branch_management_lead)
    );
$$;

CREATE FUNCTION knowledge.professional_affiliation_search_inputs(
    candidates knowledge.lobbying_documented_candidate[], applicants uuid[])
RETURNS SETOF knowledge.professional_affiliation_search_input
LANGUAGE sql STABLE AS $$
    SELECT * FROM knowledge.collaborator_affiliation_search_inputs($1, $2)
    UNION ALL
    SELECT * FROM knowledge.lobbying_branch_affiliation_search_inputs($2);
$$;

CREATE OR REPLACE FUNCTION knowledge.professional_affiliation_search_needs(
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
    SELECT input.person_request_key, input.siren, input.given_name, input.family_name, input.employer_name,
           input.after_on, input.registry_document_id, input.proofs
    FROM knowledge.professional_affiliation_search_inputs($1, $2) AS input;
$$;

CREATE OR REPLACE VIEW knowledge.professional_affiliation_search_need AS
SELECT need.person_request_key, need.siren, need.given_name, need.family_name, need.employer_name,
       need.after_on, need.registry_document_id, need.proofs, need.premise_observation_ids
FROM knowledge.professional_affiliation_search_inputs(ARRAY(
    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
), NULL) AS need;

CREATE OR REPLACE VIEW knowledge.pending_professional_affiliation AS
SELECT person_request_key AS request_key, given_name, family_name, after_on, registry_document_id, proofs, premise_observation_ids
FROM knowledge.professional_affiliation_search_need;

CREATE OR REPLACE VIEW knowledge.groupe_sos_affiliation_search_lead AS
SELECT siren AS request_key, given_name, family_name, employer_name, after_on, registry_document_id, proofs, premise_observation_ids
FROM knowledge.professional_affiliation_search_need
WHERE siren IS NOT NULL;

CREATE FUNCTION knowledge.professional_affiliation_search_premises(grouped_observations bigint[])
RETURNS bigint[] LANGUAGE sql IMMUTABLE AS $$
    SELECT ARRAY(
        SELECT DISTINCT observation_id FROM unnest($1) AS witness(observation_id)
        WHERE observation_id IS NOT NULL ORDER BY observation_id
    );
$$;

CREATE FUNCTION knowledge.reconcile_professional_affiliation_search_requests(
    needs knowledge.professional_affiliation_search_input[], person_keys text[], sirens text[],
    verified_anchor_event_id uuid, retained_context_event_ids uuid[])
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    verified record;
BEGIN
    FOR verified IN
        WITH providers AS (
            SELECT kind, by_person, CASE WHEN by_person THEN $2 ELSE $3 END AS keys
            FROM (VALUES ('senate-affiliation-search', true), ('assemblee-affiliation-search', true), ('groupe-sos-news', false))
                AS provider(kind, by_person)
        ), lead_context AS MATERIALIZED (
            SELECT lead.*, knowledge.documentary_nominal_admission_event(canonical_id, former_proof, appointment_proof) AS event_id
            FROM (SELECT DISTINCT canonical_id, former_proof, appointment_proof FROM unnest($1)) AS lead
        ), grouped_inputs AS (
            SELECT provider.kind, target.request_key, max(need.registry_document_id) AS document_id,
                   jsonb_agg(DISTINCT need.proofs ORDER BY need.proofs) AS proof_groups,
                   -- The simple batch admission still requires a witness from the publication in every group.
                   CASE WHEN bool_and(EXISTS (
                       SELECT FROM ingestion.observation AS witness
                       WHERE witness.id = ANY(need.proofs) AND witness.batch_id = event.import_id
                   )) THEN event.event_id END AS admission_event_id,
                   bool_and(premise.event_id IS NOT NULL) AS prerequisites_known,
                   array_agg(DISTINCT premise.event_id) AS nominal_event_ids,
                   knowledge.professional_affiliation_search_premises(array_agg(need.premise_observation_ids))
                       AS context_observation_ids
            FROM unnest($1) AS need
            CROSS JOIN providers AS provider
            CROSS JOIN LATERAL (
                VALUES (CASE WHEN provider.by_person THEN need.person_request_key ELSE need.siren END)
            ) AS target(request_key)
            LEFT JOIN lead_context AS premise USING (canonical_id, former_proof, appointment_proof)
            LEFT JOIN knowledge.documentary_request_admission_event() AS event ON true
            WHERE target.request_key IS NOT NULL
              AND (provider.keys IS NULL OR target.request_key = ANY(provider.keys))
            GROUP BY provider.kind, target.request_key, event.event_id
        ), inputs AS MATERIALIZED (
            SELECT *, sha256(convert_to(proof_groups::text, 'UTF8')) AS fingerprint,
                   ARRAY(SELECT DISTINCT context_id FROM unnest($5 || nominal_event_ids) AS context(context_id)
                         WHERE context_id IS NOT NULL AND context_id IS DISTINCT FROM $4
                         ORDER BY context_id) AS context_event_ids
            FROM grouped_inputs
        ), admitted AS (
            INSERT INTO knowledge.enrichment_request AS existing
                (kind, request_key, input_revision, priority, documentary_input, admission_event_id)
            SELECT kind, request_key, document_id, 90, fingerprint, admission_event_id FROM inputs ORDER BY kind, request_key
            ON CONFLICT (kind, request_key) DO UPDATE
            SET (documentary_input, documentary_generation, admission_event_id, input_revision, next_attempt_at, attempts, outcome) = (
                SELECT EXCLUDED.documentary_input, existing.documentary_generation + 1,
                       CASE WHEN changed THEN EXCLUDED.admission_event_id END,
                       greatest(existing.input_revision, EXCLUDED.input_revision),
                       CASE WHEN (changed OR restart) AND existing.lease_token IS NULL
                            THEN statement_timestamp() ELSE existing.next_attempt_at END,
                       CASE WHEN changed OR restart OR existing.lease_token IS NOT NULL THEN 0 ELSE existing.attempts END,
                       CASE WHEN NOT (changed OR restart) OR existing.lease_token IS NOT NULL THEN existing.outcome END
                FROM (VALUES (
                    existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input,
                    (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL) IS TRUE
                )) AS generation(changed, restart)
            )
            WHERE existing.outcome IS DISTINCT FROM 'withdrawn' AND (
                existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR
                (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL) OR
                -- A nominal premise can change while the provider proof hash stays the same.
                -- Advance the generation to invalidate any outstanding lease on those premises.
                (existing.documentary_anchor_event_id IS NOT NULL AND EXISTS (
                    SELECT FROM inputs AS current
                    WHERE (current.kind, current.request_key) = (existing.kind, existing.request_key)
                      AND (NOT current.prerequisites_known
                           OR existing.documentary_context_observation_ids IS DISTINCT FROM current.context_observation_ids
                           OR NOT current.nominal_event_ids <@ (existing.documentary_context_event_ids
                                                               || existing.documentary_anchor_event_id))
                ))
            )
            RETURNING kind, request_key, input_revision, documentary_generation, documentary_input
        ), cleared AS (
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
              AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key))
        )
        SELECT admitted.*, input.proof_groups, input.context_event_ids, input.context_observation_ids
        FROM admitted
        JOIN inputs AS input USING (kind, request_key)
        WHERE $4 IS NOT NULL AND input.prerequisites_known
          AND ingestion.documentary_admission_proofs_match(input.proof_groups, admitted.documentary_input)
          -- The statement snapshot shows the input before the upsert, including same-hash retries.
          AND NOT EXISTS (
              SELECT FROM knowledge.enrichment_request AS before
              WHERE (before.kind, before.request_key, before.documentary_input)
                    = (admitted.kind, admitted.request_key, admitted.documentary_input)
          )
    LOOP
        -- The generation change clears old attribution before this update records the verified inputs.
        UPDATE knowledge.enrichment_request AS request
        SET documentary_anchor_event_id = $4, documentary_proof_groups = verified.proof_groups,
            documentary_context_event_ids = verified.context_event_ids,
            documentary_context_observation_ids = verified.context_observation_ids
        WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.documentary_input)
            = (verified.kind, verified.request_key, verified.input_revision, verified.documentary_generation, verified.documentary_input);
    END LOOP;
END;
$$;

CREATE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[],
    anchor_event_id uuid, context_event_ids uuid[])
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
            ARRAY(SELECT need
                  FROM knowledge.professional_affiliation_search_inputs(
                      candidates, ARRAY(SELECT entity_id FROM contributors)) AS need),
            ARRAY(SELECT request_key FROM keys WHERE by_person),
            ARRAY(SELECT request_key FROM keys WHERE NOT by_person), anchor_event_id, context_event_ids
        )
    ELSE knowledge.reconcile_professional_affiliation_search_requests(
        ARRAY(
            SELECT need
            FROM knowledge.professional_affiliation_search_inputs(
                CASE WHEN EXISTS (SELECT FROM current_stage) THEN ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documentary_candidate_projection
                ) ELSE ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
                ) END, NULL
            ) AS need
        ), NULL, NULL, anchor_event_id, context_event_ids
    ) END;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[])
RETURNS void LANGUAGE sql VOLATILE AS $$
    SELECT knowledge.refresh_staged_professional_affiliation_search_requests($1, $2, NULL, '{}');
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_professional_affiliation_search_requests()
RETURNS void LANGUAGE sql AS $$
    SELECT knowledge.reconcile_professional_affiliation_search_requests(
        ARRAY(SELECT need FROM knowledge.professional_affiliation_search_inputs(ARRAY(
            SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
        ), NULL) AS need), NULL, NULL, NULL, '{}');
$$;

DROP FUNCTION knowledge.reconcile_professional_affiliation_search_requests(
    knowledge.professional_affiliation_search_need[], text[], text[]);
DROP FUNCTION knowledge.collaborator_affiliation_search_needs(knowledge.lobbying_documented_candidate[], uuid[]);
DROP FUNCTION knowledge.lobbying_branch_affiliation_search_needs(uuid[]);
