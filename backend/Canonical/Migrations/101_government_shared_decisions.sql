ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration', 'government_appointment')
    ),
    ADD CHECK (method <> 'government_appointment' OR (
        rule_version = 1 AND reference_id ~ '^JORFTEXT[0-9]{12}(#JORFARTI[0-9]{12})?$'
    )),
    ADD COLUMN government_dila_position_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'government_appointment' THEN claim_observation_id END
    ) STORED REFERENCES knowledge.position (observation_id),
    ADD COLUMN government_hatvp_declaration_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'government_appointment' THEN decision_observation_id END
    ) STORED REFERENCES knowledge.declaration (observation_id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration', 'government_appointment')
    ),
    ADD CONSTRAINT identity_resolution_transition_evidence_key
        UNIQUE (id, claim_observation_id, decision_observation_id, rule_version, method);

CREATE TABLE knowledge.government_identity_decision_evidence (
    transition_id bigint NOT NULL,
    dila_observation_id bigint NOT NULL REFERENCES knowledge.position (observation_id),
    jorf_observation_id bigint NOT NULL REFERENCES knowledge.nominal_decision (observation_id),
    hatvp_observation_id bigint NOT NULL REFERENCES knowledge.position (observation_id),
    hatvp_declaration_observation_id bigint NOT NULL REFERENCES knowledge.declaration (observation_id),
    jorf_id uuid NOT NULL REFERENCES knowledge.identity (id),
    reference_id text NOT NULL CHECK (reference_id ~ '^JORFTEXT[0-9]{12}(#JORFARTI[0-9]{12})?$'),
    official_reference text NOT NULL,
    starts_on date NOT NULL,
    uses_signature boolean NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    method text GENERATED ALWAYS AS ('government_appointment'::text) STORED NOT NULL,
    PRIMARY KEY (transition_id, jorf_observation_id, hatvp_observation_id, reference_id),
    FOREIGN KEY (transition_id, dila_observation_id, hatvp_declaration_observation_id, rule_version, method)
        REFERENCES knowledge.identity_resolution_transition (id, claim_observation_id, decision_observation_id, rule_version, method)
);

CREATE FUNCTION read_model.government_identity_allows_members(
    anchor_id uuid, decision_subject_id uuid, declarant_id uuid
) RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT NOT EXISTS (
    SELECT FROM knowledge.identity AS canonical
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = canonical.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = 'canonical:person:' || canonical.source_entity_id
    WHERE canonical.id = anchor_id
  )
  -- A direct exclusion invalidates the combined proof, including the companion edge.
  AND NOT EXISTS (
    SELECT FROM knowledge.identity_exclusion_partners(anchor_id) AS partner
    WHERE partner IN (declarant_id, decision_subject_id)
  )
  AND NOT EXISTS (
    SELECT FROM knowledge.identity_exclusion_partners(declarant_id) AS partner WHERE partner = decision_subject_id
  )
  AND NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS established
    WHERE ((established.alias_id IN (anchor_id, declarant_id, decision_subject_id)
            AND established.canonical_id <> anchor_id)
        OR established.canonical_id IN (declarant_id, decision_subject_id))
      AND NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
        WHERE partner = established.alias_id
      )
  )
  AND NOT EXISTS (
    SELECT FROM read_model.hatvp_parliament_identity_link_evidence AS established
    WHERE established.alias_id = declarant_id
      AND NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
        WHERE partner = established.alias_id
      )
  );
$$;

CREATE OR REPLACE VIEW read_model.government_identity_proof_evidence AS
SELECT proof.*, dila.locator AS dila_locator, dila.document_id AS dila_document_id,
       jorf.locator AS jorf_locator, jorf.context_locator AS jorf_context_locator, jorf.document_id AS jorf_document_id,
       hatvp.locator AS hatvp_locator, hatvp.document_id AS hatvp_document_id,
       filing.locator AS hatvp_declaration_locator
FROM knowledge.government_identity_proof AS proof
CROSS JOIN LATERAL (
    SELECT position.locator, position.document_id, position.document_references
    FROM read_model.position AS position
    WHERE position.observation_id = proof.dila_observation_id AND position.person_id = proof.canonical_id
      AND position.source = 'dila'
    LIMIT 1
) AS dila
CROSS JOIN LATERAL (
    SELECT decision.locator, decision.context_locator, decision.document_id
    FROM read_model.government_nominal_decision_proof AS decision
    WHERE decision.observation_id = proof.jorf_observation_id AND decision.subject_id = proof.jorf_id
    LIMIT 1
) AS jorf
CROSS JOIN LATERAL (
    SELECT position.locator, position.document_id
    FROM read_model.position AS position
    WHERE position.observation_id = proof.hatvp_observation_id AND position.person_id = proof.hatvp_id
      AND position.source = 'hatvp'
    LIMIT 1
) AS hatvp
CROSS JOIN LATERAL (
    SELECT declaration.locator
    FROM read_model.declaration AS declaration
    WHERE declaration.observation_id = proof.hatvp_declaration_observation_id AND declaration.person_id = proof.hatvp_id
      AND declaration.source = 'hatvp' AND declaration.document_id = hatvp.document_id
    LIMIT 1
) AS filing
WHERE proof.official_reference = ANY(dila.document_references)
  AND 3 = (
    SELECT count(*) FROM knowledge.source_projection AS edition
    WHERE edition.source IN ('dila', 'hatvp', 'jorf')
      AND read_model.source_edition_is_current(edition.source, edition.revision)
  )
  AND read_model.government_identity_allows_members(proof.canonical_id, proof.jorf_id, proof.hatvp_id);

WITH legacy_proofs AS MATERIALIZED (
    SELECT proof.*,
           dila.observation_id IS NOT NULL AND act.observation_id IS NOT NULL
               AND mandate.observation_id IS NOT NULL AND filing.observation_id IS NOT NULL AS has_typed_evidence,
           EXISTS (
               SELECT FROM read_model.government_identity_proof_evidence AS validated
               WHERE validated.hatvp_id = proof.hatvp_id
                 AND (validated.canonical_id, validated.jorf_id, validated.dila_observation_id,
                      validated.jorf_observation_id, validated.hatvp_observation_id,
                      validated.hatvp_declaration_observation_id, validated.reference_id,
                      validated.official_reference, validated.starts_on, validated.uses_signature) =
                     (proof.canonical_id, proof.jorf_id, proof.dila_observation_id,
                      proof.jorf_observation_id, proof.hatvp_observation_id,
                      proof.hatvp_declaration_observation_id, proof.reference_id,
                      proof.official_reference, proof.starts_on, proof.uses_signature)
           ) AS is_current
    FROM knowledge.government_identity_proof AS proof
    LEFT JOIN knowledge.position AS dila ON dila.observation_id = proof.dila_observation_id
    LEFT JOIN knowledge.nominal_decision AS act ON act.observation_id = proof.jorf_observation_id
    LEFT JOIN knowledge.position AS mandate ON mandate.observation_id = proof.hatvp_observation_id
    LEFT JOIN knowledge.declaration AS filing ON filing.observation_id = proof.hatvp_declaration_observation_id
), backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT dila_observation_id, hatvp_declaration_observation_id, canonical_id, hatvp_id, reference_id,
           1, CASE WHEN is_current THEN 'confirmed' ELSE 'superseded' END, 'government_appointment'
    FROM legacy_proofs
    WHERE has_typed_evidence
    RETURNING claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
), recorded AS (
    INSERT INTO knowledge.identity_resolution_transition (
        claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
    )
    SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
    FROM backfilled
    RETURNING id, claim_observation_id, decision_observation_id
), recorded_proofs AS (
    INSERT INTO knowledge.government_identity_decision_evidence (
        transition_id, dila_observation_id, jorf_observation_id, hatvp_observation_id,
        hatvp_declaration_observation_id, jorf_id, reference_id, official_reference, starts_on, uses_signature
    )
    SELECT event.id, proof.dila_observation_id, proof.jorf_observation_id, proof.hatvp_observation_id,
           proof.hatvp_declaration_observation_id, proof.jorf_id, proof.reference_id, proof.official_reference,
           proof.starts_on, proof.uses_signature
    FROM legacy_proofs AS proof
    JOIN recorded AS event ON (event.claim_observation_id, event.decision_observation_id) =
                              (proof.dila_observation_id, proof.hatvp_declaration_observation_id)
    WHERE proof.has_typed_evidence
)
DELETE FROM knowledge.government_identity_proof AS stored
USING legacy_proofs AS proof
WHERE stored.hatvp_id = proof.hatvp_id
  AND (NOT proof.has_typed_evidence OR NOT proof.is_current);

ALTER TABLE knowledge.government_identity_proof
    ADD COLUMN rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    ADD COLUMN method text GENERATED ALWAYS AS ('government_appointment'::text) STORED NOT NULL,
    ADD FOREIGN KEY (dila_observation_id, hatvp_declaration_observation_id, rule_version, method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method),
    ADD FOREIGN KEY (jorf_observation_id) REFERENCES knowledge.nominal_decision (observation_id),
    ADD FOREIGN KEY (hatvp_observation_id) REFERENCES knowledge.position (observation_id);
