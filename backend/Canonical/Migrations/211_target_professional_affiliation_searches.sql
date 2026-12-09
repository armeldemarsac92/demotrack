CREATE FUNCTION knowledge.professional_affiliation_search_needs(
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
             lead.legal_organization_observation_id] AS proofs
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

CREATE OR REPLACE VIEW knowledge.professional_affiliation_search_need AS
SELECT need.*
FROM knowledge.professional_affiliation_search_needs(ARRAY(
    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
), NULL) AS need;

CREATE FUNCTION knowledge.reconcile_professional_affiliation_search_requests(
    needs knowledge.professional_affiliation_search_need[], person_keys text[], sirens text[])
RETURNS void LANGUAGE sql AS $$
    WITH providers AS (
        SELECT kind, by_person, CASE WHEN by_person THEN $2 ELSE $3 END AS keys
        FROM (VALUES ('senate-affiliation-search', true), ('assemblee-affiliation-search', true), ('groupe-sos-news', false))
            AS provider(kind, by_person)
    ), inputs AS MATERIALIZED (
        SELECT provider.kind, target.request_key, max(need.registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT need.proofs ORDER BY need.proofs)::text, 'UTF8')) AS fingerprint
        FROM unnest($1) AS need
        CROSS JOIN providers AS provider
        CROSS JOIN LATERAL (
            VALUES (CASE WHEN provider.by_person THEN need.person_request_key ELSE need.siren END)
        ) AS target(request_key)
        WHERE provider.keys IS NULL OR target.request_key = ANY(provider.keys)
        GROUP BY provider.kind, target.request_key
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority, documentary_input)
        SELECT kind, request_key, document_id, 90, fingerprint FROM inputs ORDER BY kind, request_key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET documentary_input = EXCLUDED.documentary_input,
            documentary_generation = existing.documentary_generation + 1,
            input_revision = GREATEST(existing.input_revision, EXCLUDED.input_revision),
            next_attempt_at = CASE WHEN existing.lease_token IS NULL THEN statement_timestamp() ELSE existing.next_attempt_at END,
            attempts = 0,
            outcome = CASE WHEN existing.lease_token IS NULL THEN NULL ELSE existing.outcome END
        WHERE existing.outcome IS DISTINCT FROM 'withdrawn' AND (
            existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR
            (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL)
        )
    )
    UPDATE knowledge.enrichment_request AS existing
    SET documentary_input = NULL,
        documentary_generation = documentary_generation + 1,
        next_attempt_at = CASE WHEN lease_token IS NULL THEN NULL ELSE next_attempt_at END,
        attempts = 0,
        outcome = CASE WHEN lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
    WHERE existing.kind IN (
        SELECT provider.kind FROM providers AS provider
        WHERE provider.keys IS NULL OR existing.request_key = ANY(provider.keys)
    ) AND existing.documentary_input IS NOT NULL
      AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key));
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_professional_affiliation_search_requests()
RETURNS void LANGUAGE sql AS $$
    SELECT knowledge.reconcile_professional_affiliation_search_requests(ARRAY(
        SELECT need FROM knowledge.professional_affiliation_search_need AS need
    ), NULL, NULL);
$$;
