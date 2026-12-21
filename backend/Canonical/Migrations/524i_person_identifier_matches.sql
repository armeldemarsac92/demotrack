-- Technical keys verify that a person, its projection and its evidence
-- describe the same observation. The identifier itself is the typed assertion.
CREATE VIEW knowledge.registered_person AS
SELECT actor.entity_id, registration.observation_id, registration.authority, registration.identifier,
       registration.is_primary, registration.reference_id, registration.record_locator, document.sha256 AS document_sha256
FROM ingestion.person_registration registration
JOIN ingestion.person_observation person USING (observation_id)
CROSS JOIN LATERAL (
    SELECT * FROM read_model.projected_identity
    WHERE observation_id = person.observation_id AND kind = 'person'
      AND source_entity_id = person.source_entity_id
    LIMIT 1
) AS actor
JOIN ingestion.batch batch ON batch.id = person.batch_id AND batch.publication_scope = ''
    AND (batch.source, batch.revision, batch.document_id) = (actor.source, actor.revision, actor.document_id)
LEFT JOIN ingestion.observation_document original ON original.observation_id = registration.observation_id
JOIN ingestion.document document ON document.id = coalesce(original.document_id, batch.document_id)
JOIN knowledge.source_projection current ON (current.source, current.revision) = (actor.source, actor.revision)
JOIN knowledge.identity registered ON registered.id = actor.entity_id
    AND (registered.source, registered.kind, registered.source_entity_id) =
        (actor.source, actor.kind, actor.source_entity_id)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation proof
    WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id, proof.source_record_id) =
          (actor.observation_id, batch.id, actor.kind, actor.external_id, actor.source_record_id)
      AND proof.assertion_kind = 'official_record'
    LIMIT 1
) AS visible
WHERE NOT EXISTS (
    SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
      AND newer.publication_scope = '' AND newer.revision > batch.revision);

-- Enumerate potential matches cheaply, including witnesses not currently
-- visible and earlier decisions whose proofs may have disappeared.
CREATE VIEW knowledge.person_registration_review_key AS
SELECT registration.reference_id
FROM ingestion.person_registration registration
JOIN ingestion.person_observation person USING (observation_id)
JOIN ingestion.batch batch ON batch.id = person.batch_id AND batch.publication_scope = ''
JOIN knowledge.source_projection current ON (current.source, current.revision) = (batch.source, batch.revision)
GROUP BY registration.authority, registration.identifier, registration.reference_id
HAVING bool_or(registration.is_primary) AND bool_or(NOT registration.is_primary)
UNION
SELECT reference_id FROM knowledge.identity_candidate
WHERE (method, rule_version) = ('exact_provider_id', 1) AND state <> 'superseded';

-- Both publication readers perform the same bounded lookup by observation.
-- The confirmations themselves are recorded by PersonRegistrations in C#.
CREATE FUNCTION read_model.person_registration_proof_at(requested_canonical uuid, canonical_proof bigint,
    requested_alias uuid, alias_proof bigint, requested_reference text)
RETURNS TABLE(identifier text) LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT anchor.identifier
    FROM knowledge.registered_person anchor
    JOIN knowledge.registered_person peer ON (peer.authority, peer.identifier) = (anchor.authority, anchor.identifier)
    WHERE (anchor.entity_id, anchor.observation_id, anchor.reference_id) =
          (requested_canonical, canonical_proof, requested_reference)
      AND (peer.entity_id, peer.observation_id) = (requested_alias, alias_proof)
      AND anchor.is_primary AND NOT peer.is_primary AND anchor.document_sha256 <> peer.document_sha256
$$;

DO $publication$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.provider_identity_link_evidence AS
        SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, NULL::bigint AS claim_observation_id,
               NULL::bigint AS decision_observation_id, NULL::text AS reference_id, d.rule_version, d.method,
               d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
               proof.identifier AS provider_entity_id
        FROM knowledge.identity_candidate d
        JOIN knowledge.identity_publication_proof_adapter adapter ON adapter.method = d.method AND adapter.direct_rule_version = d.rule_version
        CROSS JOIN LATERAL read_model.person_registration_proof_at(d.claimant_id, d.claim_observation_id,
            d.subject_id, d.decision_observation_id, d.reference_id) proof
        WHERE d.method = 'exact_provider_id' AND d.state = 'confirmed';

        DROP VIEW read_model.provider_person_proof;
    ELSE
        CREATE OR REPLACE VIEW read_model.unfiltered_identified_person_link AS
        SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
        FROM knowledge.identity_candidate decision
        WHERE (decision.rule_version, decision.state) = (1, 'confirmed')
          AND decision.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration')
          AND CASE WHEN decision.method = 'exact_provider_id' THEN EXISTS (
              SELECT FROM read_model.person_registration_proof_at(decision.claimant_id, decision.claim_observation_id,
                  decision.subject_id, decision.decision_observation_id, decision.reference_id))
          ELSE EXISTS (
              SELECT FROM read_model.parliament_proofs_for_pair(decision.claimant_id, decision.subject_id))
          END;
    END IF;
END;
$publication$;

DROP FUNCTION knowledge.reconcile_provider_people(text, text);
DROP FUNCTION knowledge.reconcile_provider_references(text[]);
DROP FUNCTION knowledge.reconcile_provider_references(text[], text[]);
DROP VIEW knowledge.provider_reference_key;
DROP VIEW knowledge.provider_reference_input;
DROP INDEX ingestion.provider_reference_observation;
DROP INDEX ingestion.provider_person_batch;
