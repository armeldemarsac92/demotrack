ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career', 'official_position_affiliation')
    ),
    ADD CHECK (method <> 'official_position_affiliation' OR (
        rule_version = 1 AND reference_id = '' AND coalesce(competition_scope, '') <> ''
    )),
    ADD COLUMN directory_affiliation_position_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'official_position_affiliation' THEN claim_observation_id END
    ) STORED REFERENCES ingestion.position_observation (observation_id),
    ADD COLUMN hearing_affiliation_position_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'official_position_affiliation' THEN decision_observation_id END
    ) STORED REFERENCES ingestion.position_observation (observation_id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career', 'official_position_affiliation')
    );

-- The textual keys and party proofs belong to the same edition as the role.
CREATE VIEW knowledge.official_public_position_input AS
SELECT position.observation_id, position.person_id, position.source, position.revision, batch.publication_scope,
       person.normalized_name AS person_name, organization.normalized_name AS organization_name,
       detail.normalized_title, role_observation.observed_on,
       person.observation_id AS person_observation_id, organization.observation_id AS organization_observation_id
FROM read_model.projected_position AS position
JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (batch.id, detail.person_key)
JOIN ingestion.organization_observation AS organization
    ON (organization.batch_id, organization.source_entity_id) = (batch.id, detail.organization_key)
JOIN ingestion.observation AS role_observation ON role_observation.id = position.observation_id
WHERE role_observation.assertion_kind = 'official_record' AND NOT detail.temporal_conflict
  AND (
      (position.source = 'dila' AND batch.publication_scope = ''
       AND detail.position_kind = 'administrative_assignment' AND detail.temporal_status = 'observed_current'
       AND person.given_name ~ '[[:alpha:]]{2}' AND person.family_name ~ '[[:alpha:]]{2}'
       AND organization.organization_kind = 'administrative_service' AND organization.sector = 'public')
      OR (position.source = 'assemblee-hearings' AND batch.publication_scope <> ''
          AND detail.position_kind IN ('professional_affiliation', 'institutional_relations')
          AND detail.temporal_status = 'unknown')
  );

CREATE VIEW knowledge.official_public_position_proof AS
SELECT input.* FROM knowledge.official_public_position_input AS input
WHERE read_model.career_edition_is_current(input.source, input.revision)
  AND EXISTS (SELECT FROM ingestion.public_observation AS position WHERE position.id = input.observation_id)
  AND EXISTS (SELECT FROM ingestion.public_observation AS person WHERE person.id = input.person_observation_id)
  AND EXISTS (SELECT FROM ingestion.public_observation AS employer WHERE employer.id = input.organization_observation_id)
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id IN (input.observation_id, input.person_observation_id, input.organization_observation_id)
  );

CREATE FUNCTION knowledge.official_position_affiliation_candidates(scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH hearings AS MATERIALIZED (
        SELECT * FROM knowledge.official_public_position_input WHERE source = 'assemblee-hearings'
          AND (scope_key IS NULL OR publication_scope = scope_key)
          AND (aliases IS NULL OR person_id = ANY(aliases))
    ), directory_positions AS MATERIALIZED (
        SELECT * FROM knowledge.official_public_position_input WHERE source = 'dila'
          AND (claimants IS NULL OR person_id = ANY(claimants))
    ), matching AS MATERIALIZED (
        SELECT directory.person_id AS claimant_id, hearing.person_id AS subject_id,
               directory.observation_id AS claim_observation_id, hearing.observation_id AS decision_observation_id,
               hearing.publication_scope AS competition_scope
        FROM hearings AS hearing
        JOIN directory_positions AS directory ON
            (directory.person_name, directory.organization_name, directory.normalized_title) =
                (hearing.person_name, hearing.organization_name, hearing.normalized_title)
        WHERE strpos(hearing.person_name, ' ') > 0 AND hearing.organization_name <> '' AND hearing.normalized_title <> ''
          AND abs(directory.observed_on - hearing.observed_on) <= 31
    )
    SELECT matching.* FROM matching
    CROSS JOIN LATERAL (
        SELECT FROM knowledge.official_public_position_proof AS proof
        WHERE proof.observation_id = matching.claim_observation_id LIMIT 1
    ) AS directory_proof
    CROSS JOIN LATERAL (
        SELECT FROM knowledge.official_public_position_proof AS proof
        WHERE proof.observation_id = matching.decision_observation_id LIMIT 1
    ) AS hearing_proof;
$$;

CREATE FUNCTION knowledge.official_position_has_competing_link(claimant uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS proof
        WHERE proof.alias_id = alias AND proof.canonical_id <> claimant
    );
$$;

CREATE VIEW read_model.official_position_affiliation_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id, NULL::text AS reference_id,
       candidate.rule_version, candidate.method, candidate.claim_observation_id AS canonical_observation_id,
       candidate.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS candidate
WHERE candidate.method = 'official_position_affiliation' AND candidate.rule_version = 1 AND candidate.state = 'confirmed'
  AND EXISTS (
      SELECT FROM knowledge.official_public_position_proof AS directory
      WHERE directory.observation_id = candidate.claim_observation_id AND directory.person_id = candidate.claimant_id
        AND directory.source = 'dila'
  ) AND EXISTS (
      SELECT FROM knowledge.official_public_position_proof AS hearing
      WHERE hearing.observation_id = candidate.decision_observation_id AND hearing.person_id = candidate.subject_id
        AND hearing.source = 'assemblee-hearings' AND hearing.publication_scope = candidate.competition_scope
  );

CREATE OR REPLACE VIEW read_model.identity_link_evidence AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS nominal
UNION ALL
SELECT assembly.* FROM read_model.assemblee_identity_link_evidence AS assembly
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
        NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
        proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
  FROM read_model.hatvp_parliament_identity_link_evidence AS proof
  ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id)
UNION ALL
SELECT government.* FROM read_model.government_identity_link_evidence AS government
WHERE NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS nominal
    WHERE (nominal.canonical_id, nominal.alias_id) = (government.canonical_id, government.alias_id)
)
UNION ALL
SELECT senate.* FROM read_model.senate_biography_identity_link_evidence AS senate
UNION ALL
SELECT lobbying.* FROM read_model.lobbying_documented_identity_link_evidence AS lobbying
UNION ALL
SELECT affiliation.* FROM read_model.official_position_affiliation_link_evidence AS affiliation;

CREATE OR REPLACE VIEW knowledge.identity_link_candidate_endpoints AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
WHERE (decision.method, decision.rule_version) IN (('nominal_document', 2), ('official_position_affiliation', 1))
  AND decision.state = 'confirmed'
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_provider_id'
FROM knowledge.assemblee_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_hatvp_parliament_declaration'
FROM knowledge.hatvp_parliament_identity_link AS link
UNION ALL
SELECT proof.canonical_id, proof.hatvp_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT proof.canonical_id, proof.jorf_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'nominal_document'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_provider_id'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_hatvp_parliament_declaration'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.hatvp_parliament_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'government_appointment'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.government_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'senate_biography_mandates'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.senate_biography_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'documented_lobbying_career'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.lobbying_documented_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'official_position_affiliation'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.official_position_affiliation_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
END;
$$;
