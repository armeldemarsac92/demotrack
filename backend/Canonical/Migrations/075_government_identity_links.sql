ALTER TABLE ingestion.nominal_decision_observation
    ADD COLUMN government_act_silent boolean NOT NULL DEFAULT false,
    ADD CHECK (NOT government_act_silent OR (decision_kind = 'nomination' AND effective_on IS NULL));

-- A newer extraction may remap identical bytes. Acceptance still serializes by source
-- and rejects a different publisher file or digest at the same edition order.
DROP INDEX ingestion.batch_incremental_edition_idx;
CREATE INDEX batch_incremental_edition_idx ON ingestion.batch (source, edition_order, revision DESC)
    WHERE publication_mode = 'incremental';

CREATE TABLE knowledge.government_identity_proof (
    canonical_id uuid NOT NULL REFERENCES knowledge.identity (id),
    jorf_id uuid NOT NULL REFERENCES knowledge.identity (id),
    hatvp_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    dila_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    jorf_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    hatvp_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    hatvp_declaration_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    reference_id text NOT NULL CHECK (reference_id ~ '^JORFTEXT[0-9]{12}(#JORFARTI[0-9]{12})?$'),
    official_reference text NOT NULL,
    starts_on date NOT NULL,
    uses_signature boolean NOT NULL,
    CHECK (canonical_id <> jorf_id AND canonical_id <> hatvp_id AND jorf_id <> hatvp_id)
);
CREATE INDEX government_identity_canonical_idx ON knowledge.government_identity_proof (canonical_id);
CREATE INDEX government_identity_jorf_idx ON knowledge.government_identity_proof (jorf_id);

CREATE VIEW read_model.government_nominal_decision_proof AS
SELECT decision.*, detail.government_act_silent
FROM read_model.nominal_decision AS decision
JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
WHERE decision.source = 'jorf' AND decision.decision_kind = 'nomination'
  -- A newer scoped edition can revise another operative article of the same decree.
  AND NOT EXISTS (
    SELECT FROM knowledge.nominal_article_revision AS replacement
    JOIN ingestion.batch AS replacement_batch ON replacement_batch.id = replacement.batch_id
    WHERE replacement.source = 'jorf' AND replacement.text_id = decision.text_id
      AND (replacement.edition_order, replacement_batch.revision) > (batch.edition_order, batch.revision)
  );

CREATE VIEW read_model.government_identity_proof_evidence AS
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
  AND NOT EXISTS (
    SELECT FROM ingestion.source AS accepted
    LEFT JOIN knowledge.source_projection AS published ON published.source = accepted.key
    WHERE accepted.key IN ('dila', 'hatvp', 'jorf') AND accepted.revision <> coalesce(published.revision, 0)
  )
  AND NOT EXISTS (
    SELECT FROM knowledge.identity AS canonical
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = canonical.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = 'canonical:person:' || canonical.source_entity_id
    WHERE canonical.id = proof.canonical_id
  )
  -- A direct exclusion invalidates the combined proof, including the companion edge.
  AND NOT EXISTS (
    SELECT FROM knowledge.identity_exclusion_partners(proof.canonical_id) AS partner
    WHERE partner IN (proof.hatvp_id, proof.jorf_id)
  )
  AND NOT EXISTS (
    SELECT FROM knowledge.identity_exclusion_partners(proof.hatvp_id) AS partner WHERE partner = proof.jorf_id
  )
  AND NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS established
    WHERE ((established.alias_id IN (proof.canonical_id, proof.hatvp_id, proof.jorf_id)
            AND established.canonical_id <> proof.canonical_id)
        OR established.canonical_id IN (proof.hatvp_id, proof.jorf_id))
      AND NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
        WHERE partner = established.alias_id
      )
  )
  AND NOT EXISTS (
    SELECT FROM read_model.hatvp_parliament_identity_link_evidence AS established
    WHERE established.alias_id = proof.hatvp_id
      AND NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(established.canonical_id) AS partner
        WHERE partner = established.alias_id
      )
  );

-- Expose each alias as an indexed underlying column so a graph or identity
-- lookup can narrow candidates before checking the source proofs.
CREATE VIEW knowledge.government_identity_member AS
SELECT canonical_id, hatvp_id AS alias_id, hatvp_id, hatvp_declaration_observation_id AS alias_observation_id
FROM knowledge.government_identity_proof
UNION ALL
SELECT canonical_id, jorf_id AS alias_id, hatvp_id, jorf_observation_id AS alias_observation_id
FROM knowledge.government_identity_proof;

CREATE FUNCTION read_model.government_identity_proof_evidence_for(declarant_id uuid)
RETURNS SETOF read_model.government_identity_proof_evidence
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN QUERY
    SELECT proof.*
    FROM read_model.government_identity_proof_evidence AS proof
    WHERE proof.hatvp_id = declarant_id;
END;
$$;

CREATE VIEW read_model.government_identity_link_evidence AS
SELECT DISTINCT ON (member.canonical_id, member.alias_id)
       member.canonical_id, member.alias_id, proof.dila_observation_id AS claim_observation_id,
       proof.jorf_observation_id AS decision_observation_id, proof.reference_id, 1 AS rule_version,
       'government_appointment'::text AS method, proof.dila_observation_id AS canonical_observation_id,
       member.alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.government_identity_member AS member
CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(member.hatvp_id) AS proof
ORDER BY member.canonical_id, member.alias_id, member.hatvp_id;

CREATE VIEW read_model.government_identity_proof AS
SELECT DISTINCT ON (member.canonical_id, member.alias_id)
       member.alias_id, member.canonical_id, proof.jorf_id, member.hatvp_id, proof.dila_observation_id,
       proof.jorf_observation_id, proof.hatvp_observation_id, proof.hatvp_declaration_observation_id,
       proof.reference_id, proof.official_reference, proof.starts_on, proof.uses_signature,
       proof.dila_locator, proof.dila_document_id, proof.jorf_locator, proof.jorf_context_locator,
       proof.jorf_document_id, proof.hatvp_locator, proof.hatvp_document_id, proof.hatvp_declaration_locator
FROM knowledge.government_identity_member AS member
CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(member.hatvp_id) AS proof
WHERE NOT read_model.identity_link_excluded(proof.canonical_id, proof.hatvp_id)
  AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.jorf_id)
ORDER BY member.canonical_id, member.alias_id, member.hatvp_id;
