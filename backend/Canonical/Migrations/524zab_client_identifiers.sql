CREATE TABLE ingestion.lobbying_client_siren_claim (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.lobbying_client_observation ON DELETE CASCADE,
    registrant_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    document_id bigint NOT NULL REFERENCES ingestion.document ON DELETE CASCADE,
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$'),
    original_authority text NOT NULL CHECK (btrim(original_authority) <> ''),
    original_reference text NOT NULL CHECK (btrim(original_reference) <> '')
);

CREATE INDEX lobbying_client_siren_claim_siren_idx ON ingestion.lobbying_client_siren_claim (siren, observation_id);

-- The adapter qualifies the declaration. Its precise proofs and document
-- remain subject to the live publication and withdrawal registers.
CREATE OR REPLACE VIEW ingestion.active_lobbying_client_siren AS
SELECT client.observation_id, client.batch_id, client.organization_key, claim.siren AS identifier, client.is_former,
       client.client_name, proof.external_id, proof.locator, claim.document_id, batch.revision,
       declaration.observation_id AS registrant_observation_id, batch.source
FROM ingestion.lobbying_client_siren_claim claim
JOIN ingestion.lobbying_client_observation client
    ON (client.observation_id, client.identifier) = (claim.observation_id, claim.siren)
JOIN ingestion.batch batch ON batch.id = client.batch_id
    AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
JOIN knowledge.source_projection active ON (active.source, active.revision) = (batch.source, batch.revision)
    AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
                    AND newer.publication_scope = '' AND newer.revision > batch.revision)
JOIN ingestion.organization_observation declaration
    ON (declaration.observation_id, declaration.batch_id, declaration.source_entity_id) =
       (claim.registrant_observation_id, client.batch_id, client.organization_key)
    AND declaration.organization_kind = 'registered_interest_organization'
JOIN ingestion.document document ON (document.source, document.id) = (batch.source, claim.document_id)
LEFT JOIN ingestion.observation_document client_piece ON client_piece.observation_id = client.observation_id
LEFT JOIN ingestion.observation_document registrant_piece ON registrant_piece.observation_id = declaration.observation_id
JOIN LATERAL (
    SELECT assertion_kind FROM ingestion.public_observation WHERE id = declaration.observation_id AND batch_id = batch.id LIMIT 1
) AS registrant_proof ON registrant_proof.assertion_kind = 'declaration'
JOIN LATERAL (
    SELECT external_id, locator, assertion_kind FROM ingestion.public_observation WHERE id = client.observation_id AND batch_id = batch.id LIMIT 1
) AS proof ON proof.assertion_kind = 'declaration'
WHERE client.identifier_type = 'SIREN'
  AND coalesce(client_piece.document_id, batch.document_id) = claim.document_id
  AND coalesce(registrant_piece.document_id, batch.document_id) = claim.document_id
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = claim.document_id);

CREATE OR REPLACE VIEW read_model.lobbying_client_siren AS
SELECT registrant.organization_id, client.*
FROM ingestion.active_lobbying_client_siren AS client
JOIN LATERAL (
    SELECT identity.entity_id AS organization_id
    FROM read_model.projected_identity AS identity
    WHERE identity.observation_id = client.registrant_observation_id AND identity.kind = 'organization'
      AND (identity.source, identity.revision, identity.source_entity_id) = (client.source, client.revision, client.organization_key)
    LIMIT 1
) AS registrant ON true;
