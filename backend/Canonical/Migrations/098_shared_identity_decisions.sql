ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN method text NOT NULL DEFAULT 'nominal_document'
        CHECK (method IN ('nominal_document', 'exact_provider_id')),
    DROP CONSTRAINT identity_resolution_transitio_claim_observation_id_decisio_fkey,
    DROP CONSTRAINT identity_resolution_transitio_contradiction_observation_id_fkey,
    ADD COLUMN nominal_contradiction_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'nominal_document' THEN contradiction_observation_id END
    ) STORED REFERENCES knowledge.nominal_decision (observation_id),
    ADD CHECK (method = 'nominal_document' OR contradiction_observation_id IS NULL);

ALTER TABLE knowledge.identity_candidate
    ADD COLUMN method text NOT NULL DEFAULT 'nominal_document'
        CHECK (method IN ('nominal_document', 'exact_provider_id')),
    DROP CONSTRAINT identity_candidate_claim_observation_id_fkey,
    DROP CONSTRAINT identity_candidate_decision_observation_id_fkey,
    DROP CONSTRAINT identity_candidate_contradiction_observation_id_fkey,
    DROP CONSTRAINT identity_candidate_pkey,
    ADD PRIMARY KEY (claim_observation_id, decision_observation_id, rule_version, method),
    ADD COLUMN nominal_claim_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'nominal_document' THEN claim_observation_id END
    ) STORED REFERENCES knowledge.position (observation_id),
    ADD COLUMN nominal_decision_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'nominal_document' THEN decision_observation_id END
    ) STORED REFERENCES knowledge.nominal_decision (observation_id),
    ADD COLUMN nominal_contradiction_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'nominal_document' THEN contradiction_observation_id END
    ) STORED REFERENCES knowledge.nominal_decision (observation_id),
    ADD COLUMN provider_claim_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'exact_provider_id' THEN claim_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id),
    ADD COLUMN provider_decision_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'exact_provider_id' THEN decision_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id),
    ADD CHECK (method = 'nominal_document' OR contradiction_observation_id IS NULL);

ALTER TABLE knowledge.identity_resolution_transition
    ADD FOREIGN KEY (claim_observation_id, decision_observation_id, rule_version, method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method);

CREATE VIEW read_model.assemblee_provider_identity_proof AS
SELECT actor.entity_id, actor.source, actor.source_entity_id, proof.id AS observation_id, proof.source_record_id
FROM read_model.projected_identity AS actor
JOIN knowledge.identity AS canonical ON canonical.id = actor.entity_id
    AND (canonical.source, canonical.kind, canonical.source_entity_id) =
        (actor.source, actor.kind, actor.source_entity_id)
JOIN ingestion.person_observation AS person ON person.observation_id = actor.observation_id
    AND person.source_entity_id = actor.source_entity_id
JOIN ingestion.batch AS batch ON batch.id = person.batch_id
    AND (batch.source, batch.revision, batch.document_id) = (actor.source, actor.revision, actor.document_id)
CROSS JOIN LATERAL (
    SELECT id, source_record_id FROM ingestion.public_observation
    WHERE (id, batch_id, kind, external_id) = (actor.observation_id, batch.id, actor.kind, actor.external_id)
      AND assertion_kind = 'official_record' AND source_record_id = actor.source_record_id
    LIMIT 1
) AS proof
WHERE actor.source IN ('assemblee', 'assemblee-archives') AND actor.kind = 'person'
  AND proof.source_record_id ~ '^PA[0-9]+$'
  AND actor.source_entity_id = 'assemblee:person:' || proof.source_record_id
  AND batch.publication_scope = '' AND read_model.source_edition_is_current(batch.source, batch.revision);

CREATE OR REPLACE VIEW read_model.assemblee_identity_link_evidence AS
SELECT link.canonical_id, link.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       NULL::text AS reference_id, 1 AS rule_version, 'exact_provider_id'::text AS method,
       link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id AS provider_entity_id
FROM knowledge.assemblee_identity_link AS link
JOIN read_model.assemblee_provider_identity_proof AS current_proof
    ON (current_proof.entity_id, current_proof.observation_id, current_proof.source_entity_id) =
       (link.canonical_id, link.canonical_observation_id, link.source_entity_id) AND current_proof.source = 'assemblee'
JOIN read_model.assemblee_provider_identity_proof AS archive_proof
    ON (archive_proof.entity_id, archive_proof.observation_id, archive_proof.source_entity_id) =
       (link.alias_id, link.alias_observation_id, link.source_entity_id) AND archive_proof.source = 'assemblee-archives'
    AND archive_proof.source_record_id = current_proof.source_record_id;

WITH legacy_links AS MATERIALIZED (
    SELECT link.*,
           CASE WHEN validated.canonical_id IS NULL THEN 'superseded' ELSE 'confirmed' END AS state
    FROM knowledge.assemblee_identity_link AS link
    JOIN ingestion.person_observation AS current_person ON current_person.observation_id = link.canonical_observation_id
    JOIN ingestion.person_observation AS archive_person ON archive_person.observation_id = link.alias_observation_id
    LEFT JOIN read_model.assemblee_identity_link_evidence AS validated
        ON (validated.canonical_id, validated.alias_id) = (link.canonical_id, link.alias_id)
), backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id, source_entity_id,
           1, state, 'exact_provider_id'
    FROM legacy_links
    RETURNING claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
)
INSERT INTO knowledge.identity_resolution_transition (
    claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
)
SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
FROM backfilled;

DELETE FROM knowledge.assemblee_identity_link AS link
WHERE NOT EXISTS (
    SELECT FROM read_model.assemblee_identity_link_evidence AS validated
    WHERE (validated.canonical_id, validated.alias_id) = (link.canonical_id, link.alias_id)
);

DROP FUNCTION knowledge.refresh_assemblee_identity_links() RESTRICT;
