ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren')
    ),
    ADD CHECK (method <> 'exact_legal_unit_siren' OR (rule_version = 1 AND reference_id ~ '^[0-9]{9}$')),
    ADD COLUMN legal_unit_observation_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'exact_legal_unit_siren' THEN claim_observation_id END
    ) STORED REFERENCES ingestion.organization_observation (observation_id),
    ADD COLUMN lobbying_organization_observation_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'exact_legal_unit_siren' THEN decision_observation_id END
    ) STORED REFERENCES ingestion.organization_observation (observation_id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren')
    );

CREATE VIEW read_model.lobbying_legal_unit_proof AS
SELECT unit.entity_id AS canonical_id, registrant.id AS alias_id,
       unit.observation_id AS canonical_observation_id, declaration.observation_id AS alias_observation_id,
       unit.siren
FROM knowledge.identity AS registrant
-- The connector emits one organization per registration key and emits a SIREN only for this key type.
JOIN read_model.projected_identity AS lobbying_projection ON lobbying_projection.entity_id = registrant.id
    AND (lobbying_projection.source, lobbying_projection.kind, lobbying_projection.source_entity_id) =
        (registrant.source, registrant.kind, registrant.source_entity_id)
JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = lobbying_projection.observation_id
    AND declaration.source_entity_id = registrant.source_entity_id
    AND declaration.organization_kind = 'registered_interest_organization'
    AND declaration.invalid_siret IS NOT TRUE
JOIN ingestion.batch AS export ON export.id = declaration.batch_id
    AND (export.source, export.revision, export.document_id) =
        (lobbying_projection.source, lobbying_projection.revision, lobbying_projection.document_id)
    AND export.publication_scope = '' AND export.publication_mode = 'snapshot'
JOIN ingestion.document AS directory ON (directory.source, directory.id) = (export.source, export.document_id)
    AND directory.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation AS proof
    WHERE (proof.id, proof.batch_id, proof.kind) = (declaration.observation_id, declaration.batch_id, declaration.kind)
      AND proof.assertion_kind = 'declaration' AND proof.locator ~ '^\$\.publications\[[0-9]+\]$'
      AND proof.external_id = registrant.source_entity_id AND proof.source_record_id = registrant.source_entity_id
    LIMIT 1
) AS declared
JOIN knowledge.identity AS canonical
    ON (canonical.source, canonical.kind, canonical.source_entity_id) =
        ('entreprises', 'organization', 'entreprises:siren:' || split_part(registrant.source_entity_id, ':', 4))
CROSS JOIN LATERAL (
    SELECT legal.entity_id, legal.observation_id, legal.revision, legal.siren
    FROM read_model.legal_unit AS legal
    WHERE legal.siren = split_part(registrant.source_entity_id, ':', 4) AND legal.entity_id = canonical.id
      AND legal.document_url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || legal.siren
    LIMIT 1
) AS unit
JOIN ingestion.organization_observation AS registry ON registry.observation_id = unit.observation_id
    AND registry.source_entity_id = canonical.source_entity_id AND registry.organization_kind = 'legal_unit'
    AND registry.invalid_siret IS NOT TRUE
JOIN ingestion.batch AS registry_batch ON registry_batch.id = registry.batch_id
    AND (registry_batch.source, registry_batch.revision, registry_batch.publication_scope) =
        (canonical.source, unit.revision, unit.siren)
JOIN read_model.projected_identity AS registry_projection ON registry_projection.entity_id = canonical.id
    AND (registry_projection.observation_id, registry_projection.kind, registry_projection.source_entity_id) =
        (registry.observation_id, canonical.kind, canonical.source_entity_id)
    AND (registry_projection.source, registry_projection.revision, registry_projection.document_id) =
        (registry_batch.source, registry_batch.revision, registry_batch.document_id)
JOIN ingestion.observation AS official
    ON (official.id, official.batch_id, official.kind) = (registry.observation_id, registry.batch_id, registry.kind)
    AND official.assertion_kind = 'official_record' AND official.locator = '$.results[0]'
    AND official.external_id = canonical.source_entity_id AND official.source_record_id = canonical.source_entity_id
WHERE registrant.source = 'lobbying' AND registrant.kind = 'organization'
  AND registrant.source_entity_id = 'lobbying:org:SIREN:' || unit.siren
  AND read_model.source_edition_is_current(export.source, export.revision)
  AND registry.registry_identifiers = ARRAY['siren:' || unit.siren]
  AND declaration.registry_identifiers = ARRAY['siren:' || unit.siren];

CREATE VIEW read_model.lobbying_legal_unit_identity_evidence AS
SELECT proof.*
FROM read_model.lobbying_legal_unit_proof AS proof
JOIN knowledge.identity_candidate AS decision
    ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id,
        decision.subject_id, decision.reference_id) =
       (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_id, proof.alias_id, proof.siren)
WHERE decision.method = 'exact_legal_unit_siren' AND decision.rule_version = 1 AND decision.state = 'confirmed';

-- Each SIREN has one accepted registry scope and one attested registrant key in the current export.
WITH backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id, siren,
           1, 'confirmed', 'exact_legal_unit_siren'
    FROM read_model.lobbying_legal_unit_proof
    RETURNING claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
)
INSERT INTO knowledge.identity_resolution_transition (
    claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
)
SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
FROM backfilled;
