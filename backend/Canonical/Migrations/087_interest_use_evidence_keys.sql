-- Check the person and proof of a declaration by their unique identifiers.
CREATE OR REPLACE VIEW read_model.declaration AS
SELECT declaration.observation_id, declaration.person_id, detail.provider_id, detail.provider_version,
       detail.declaration_kind, detail.filed_value, detail.filed_precision,
       batch.source, batch.revision, batch.document_id, observation.external_id, observation.locator
FROM knowledge.declaration AS declaration
JOIN ingestion.declaration_observation AS detail ON detail.observation_id = declaration.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
JOIN knowledge.source_projection AS projection ON projection.source = batch.source AND projection.revision = batch.revision
CROSS JOIN LATERAL (
    SELECT external_id, locator FROM ingestion.public_observation WHERE id = declaration.observation_id LIMIT 1
) AS observation
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.identity WHERE entity_id = declaration.person_id LIMIT 1
) AS person;

-- Use individual proof lookups for the unique declaration, participation and declarant.
CREATE OR REPLACE VIEW read_model.interest AS
SELECT interest.observation_id, filing.person_id, detail.interest_kind, detail.issuer_name,
       detail.capital_percentage, detail.share_count, detail.valuation_euro,
       filing.source, filing.revision, filing.document_id,
       filing.provider_id, filing.provider_version, filing.filed_value, filing.filed_precision
FROM knowledge.interest AS interest
CROSS JOIN LATERAL (
    SELECT person_id, source, revision, document_id, provider_id, provider_version, filed_value, filed_precision
    FROM read_model.declaration
    WHERE observation_id = interest.declaration_observation_id AND source = 'hatvp'
    LIMIT 1
) AS filing
JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (filing.source, filing.revision)
JOIN ingestion.interest_observation AS detail ON detail.observation_id = interest.observation_id
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
) AS evidence
JOIN ingestion.person_observation AS declarant ON (declarant.batch_id, declarant.source_entity_id)
    = (detail.batch_id, detail.person_key)
JOIN read_model.projected_identity AS subject ON subject.entity_id = filing.person_id
    AND subject.observation_id = declarant.observation_id
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = subject.observation_id LIMIT 1
) AS subject_evidence;
