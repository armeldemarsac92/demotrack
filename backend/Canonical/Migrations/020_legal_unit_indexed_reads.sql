CREATE OR REPLACE VIEW read_model.legal_unit AS
SELECT detail.siren, identity.entity_id, identity.display_name, detail.legal_form, detail.activity_code,
       detail.administrative_state, detail.created_on, detail.closed_on, detail.headquarters_siret,
       proof.id AS observation_id, proof.external_id, proof.locator, batch.source, batch.revision,
       document.producer, document.external_id AS document_key, document.version AS document_version,
       document.url AS document_url, document.sha256 AS document_sha256, document.collected_at
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (published.source, published.scope, published.revision)
JOIN ingestion.legal_unit_observation AS detail ON detail.batch_id = batch.id AND detail.siren = accepted.scope
JOIN read_model.projected_identity AS identity ON identity.source = batch.source AND identity.revision = batch.revision
    AND identity.kind = 'organization' AND identity.source_entity_id = 'entreprises:siren:' || detail.siren
CROSS JOIN LATERAL (
    SELECT id, external_id, locator
    FROM ingestion.public_observation
    WHERE id = identity.observation_id AND batch_id = batch.id
    LIMIT 1
) AS proof
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE accepted.source = 'entreprises' AND detail.outcome = 'checked'
  AND ingestion.legal_unit_has_attestation(detail.siren);
