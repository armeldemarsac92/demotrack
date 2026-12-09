ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN proof_fingerprint bytea CHECK (octet_length(proof_fingerprint) = 32);

ALTER TABLE knowledge.hatvp_parliament_decision_evidence
    ADD COLUMN index_document_id bigint,
    ADD FOREIGN KEY (index_document_id, reference_id)
        REFERENCES ingestion.hatvp_parliament_index_entry (index_id, reference_id);

-- Hash the typed proof values, independent of row order or session rendering of dates.
CREATE FUNCTION knowledge.identity_proof_fingerprint(proof jsonb)
RETURNS bytea LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT sha256(convert_to(proof::text, 'UTF8'));
$$;

CREATE FUNCTION knowledge.government_identity_proof_item(
    jorf_observation_id bigint, hatvp_observation_id bigint, jorf_id uuid, reference_id text,
    official_reference text, starts_on date, uses_signature boolean
)
RETURNS jsonb LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT jsonb_build_array(jorf_observation_id, hatvp_observation_id, jorf_id, reference_id,
                             official_reference, starts_on - DATE '2000-01-01', uses_signature);
$$;

CREATE FUNCTION knowledge.senate_biography_proof_fingerprint(
    senate_batch_id uuid, biography_batch_id uuid, senate_organization_observation_id bigint,
    biography_organization_observation_id bigint, biography_position_observation_id bigint,
    first_mandate_observation_id bigint, last_mandate_observation_id bigint, mandate_observation_ids bigint[]
)
RETURNS bytea LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT knowledge.identity_proof_fingerprint(jsonb_build_array(
        senate_batch_id, biography_batch_id, senate_organization_observation_id, biography_organization_observation_id,
        biography_position_observation_id, first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids));
$$;

CREATE FUNCTION knowledge.hatvp_parliament_identity_proof_item(
    reference_id text, declaration_observation_id bigint, xml_document_id bigint, index_document_id bigint
)
RETURNS jsonb LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT jsonb_build_array(reference_id, declaration_observation_id, xml_document_id, index_document_id);
$$;

CREATE FUNCTION knowledge.lobbying_identity_proof_fingerprint(
    proof knowledge.lobbying_documented_identity_link, planned_position bigint, planned_organization bigint,
    legal_organization bigint, branch_relationship bigint
)
RETURNS bytea LANGUAGE sql IMMUTABLE AS $$
    SELECT knowledge.identity_proof_fingerprint(jsonb_build_array(
        to_jsonb(proof),
        CASE WHEN legal_organization IS NOT NULL THEN
            jsonb_build_array(planned_position, planned_organization, legal_organization, branch_relationship)
        END));
$$;

-- Old government decisions could accumulate replacements for the same proof.
-- A legacy HATVP decision also lacks the index edition it relied on.
-- Leave the exact historical fingerprint unknown in those cases.
WITH fingerprints AS (
    SELECT transition_id, knowledge.identity_proof_fingerprint(jsonb_agg(
        knowledge.government_identity_proof_item(jorf_observation_id, hatvp_observation_id, jorf_id,
                                                 reference_id, official_reference, starts_on, uses_signature))) AS fingerprint
    FROM knowledge.government_identity_decision_evidence
    GROUP BY transition_id
    HAVING count(*) = 1
    UNION ALL
    SELECT transition_id, knowledge.senate_biography_proof_fingerprint(
        senate_batch_id, biography_batch_id, senate_organization_observation_id, biography_organization_observation_id,
        biography_position_observation_id, first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids)
    FROM knowledge.senate_biography_decision_evidence
    UNION ALL
    SELECT evidence.transition_id, knowledge.lobbying_identity_proof_fingerprint(
        evidence.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
        mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id)
    FROM knowledge.lobbying_documented_decision_evidence AS evidence
    LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = evidence.transition_id
)
UPDATE knowledge.identity_resolution_transition AS transition
SET proof_fingerprint = evidence.fingerprint
FROM fingerprints AS evidence
WHERE transition.id = evidence.transition_id AND transition.current_state IN ('confirmed', 'ambiguous');

-- Revalidate existing candidates once, even if the same source editions remain active.
CREATE TABLE knowledge.identity_proof_recheck (
    requested boolean PRIMARY KEY CHECK (requested)
);

INSERT INTO knowledge.identity_proof_recheck (requested)
SELECT true
WHERE EXISTS (
    SELECT FROM knowledge.identity_candidate AS decision
    WHERE decision.method IN ('government_appointment', 'exact_hatvp_parliament_declaration',
                              'senate_biography_mandates', 'documented_lobbying_career')
      AND decision.state IN ('confirmed', 'ambiguous')
);

CREATE FUNCTION knowledge.identity_latest_proof_fingerprint(
    method text, version integer, claim bigint, decision bigint
)
RETURNS bytea LANGUAGE sql STABLE STRICT AS $$
    SELECT latest.proof_fingerprint
    FROM knowledge.identity_resolution_transition AS latest
    WHERE (latest.method, latest.rule_version, latest.claim_observation_id, latest.decision_observation_id)
          = ($1, $2, $3, $4)
    ORDER BY latest.id DESC
    LIMIT 1;
$$;

CREATE FUNCTION knowledge.identity_proof_needs_revision(
    method text, version integer, claim bigint, decision bigint, fingerprint bytea
)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT $5 IS DISTINCT FROM knowledge.identity_latest_proof_fingerprint($1, $2, $3, $4);
$$;
