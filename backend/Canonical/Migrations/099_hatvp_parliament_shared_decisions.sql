ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check
        CHECK (method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration')),
    ADD CHECK (method <> 'exact_hatvp_parliament_declaration' OR rule_version = 1),
    ALTER COLUMN provider_claim_id SET EXPRESSION AS (
        CASE WHEN method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration') THEN claim_observation_id END
    ),
    ALTER COLUMN provider_decision_id SET EXPRESSION AS (
        CASE WHEN method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration') THEN decision_observation_id END
    );

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check
        CHECK (method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration'));

CREATE TABLE knowledge.hatvp_parliament_decision_evidence (
    canonical_observation_id bigint NOT NULL,
    alias_observation_id bigint NOT NULL,
    reference_id text NOT NULL,
    declaration_observation_id bigint NOT NULL REFERENCES ingestion.declaration_observation (observation_id),
    xml_document_id bigint NOT NULL,
    transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition (id),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    method text GENERATED ALWAYS AS ('exact_hatvp_parliament_declaration'::text) STORED NOT NULL,
    PRIMARY KEY (transition_id, reference_id, declaration_observation_id, xml_document_id),
    FOREIGN KEY (reference_id, xml_document_id)
        REFERENCES ingestion.hatvp_parliament_xml_proof (reference_id, document_id),
    FOREIGN KEY (canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method)
);

WITH current_proofs AS MATERIALIZED (
    SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
           declaration_observation_id, xml_document_id
    FROM read_model.hatvp_parliament_identity_candidate
), competing_aliases AS (
    SELECT alias_id
    FROM current_proofs
    GROUP BY alias_id
    HAVING count(DISTINCT canonical_id) > 1
), legacy_proofs AS MATERIALIZED (
    SELECT link.reference_id, link.canonical_id, link.alias_id, link.canonical_observation_id, link.alias_observation_id,
           EXISTS (
               SELECT FROM current_proofs AS proof
               WHERE (proof.reference_id, proof.canonical_id, proof.alias_id, proof.canonical_observation_id,
                      proof.alias_observation_id, proof.declaration_observation_id, proof.xml_document_id) =
                     (link.reference_id, link.canonical_id, link.alias_id, link.canonical_observation_id,
                      link.alias_observation_id, link.declaration_observation_id, link.xml_document_id)
           ) AS is_current,
           competing.alias_id IS NOT NULL AS has_competition
    FROM knowledge.hatvp_parliament_identity_link AS link
    LEFT JOIN competing_aliases AS competing ON competing.alias_id = link.alias_id
), backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id,
           coalesce(min(reference_id) FILTER (WHERE is_current), min(reference_id)), 1,
           CASE WHEN NOT bool_or(is_current) THEN 'superseded'
                WHEN has_competition THEN 'ambiguous'
                ELSE 'confirmed' END,
           'exact_hatvp_parliament_declaration'
    FROM legacy_proofs
    GROUP BY canonical_observation_id, alias_observation_id, canonical_id, alias_id, has_competition
    RETURNING claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
), recorded AS (
    INSERT INTO knowledge.identity_resolution_transition (
        claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
    )
    SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
    FROM backfilled
    RETURNING id, claim_observation_id, decision_observation_id
), recorded_proofs AS (
    INSERT INTO knowledge.hatvp_parliament_decision_evidence (
        canonical_observation_id, alias_observation_id, reference_id, declaration_observation_id, xml_document_id, transition_id
    )
    SELECT link.canonical_observation_id, link.alias_observation_id, link.reference_id,
           link.declaration_observation_id, link.xml_document_id, decision.id
    FROM knowledge.hatvp_parliament_identity_link AS link
    JOIN ingestion.hatvp_parliament_xml_proof AS proof
        ON (proof.reference_id, proof.document_id) = (link.reference_id, link.xml_document_id)
    JOIN recorded AS decision ON (decision.claim_observation_id, decision.decision_observation_id) =
        (link.canonical_observation_id, link.alias_observation_id)
)
DELETE FROM knowledge.hatvp_parliament_identity_link AS link
USING legacy_proofs AS proof
WHERE proof.reference_id = link.reference_id AND (NOT proof.is_current OR proof.has_competition);

ALTER TABLE knowledge.hatvp_parliament_identity_link
    ADD COLUMN rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    ADD COLUMN method text GENERATED ALWAYS AS ('exact_hatvp_parliament_declaration'::text) STORED NOT NULL,
    ADD FOREIGN KEY (reference_id, xml_document_id)
        REFERENCES ingestion.hatvp_parliament_xml_proof (reference_id, document_id),
    ADD FOREIGN KEY (canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method);

DROP FUNCTION knowledge.refresh_hatvp_parliament_identity_links() RESTRICT;
