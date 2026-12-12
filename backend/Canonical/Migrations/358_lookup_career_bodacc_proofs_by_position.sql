-- Locate the current position by its indexed source key before reading its declaration.
CREATE OR REPLACE VIEW ingestion.verified_bodacc_mandate AS
SELECT mandate.batch_id, position.position_observation_id, batch.publication_scope AS position_key,
       position.person_id, position.organization_id, position.declaration_observation_id,
       position.position_locator, position.declaration_locator, mandate.siren, mandate.collected_at,
       batch.revision, batch.document_id, mandate.position_observation_id AS checked_position_observation_id,
       mandate.request_hash
FROM ingestion.bodacc_mandate_check AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id AND batch.source = 'bodacc'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN LATERAL (
    SELECT current.* FROM read_model.projected_position AS seed
    CROSS JOIN LATERAL (
        SELECT proof.* FROM ingestion.current_hatvp_bodacc_position AS proof
        WHERE proof.position_observation_id = seed.observation_id
          AND proof.position_key = batch.publication_scope AND proof.request_hash = mandate.request_hash
        LIMIT 1
    ) AS current
    WHERE seed.source = 'hatvp' AND seed.external_id = batch.publication_scope
    LIMIT 1
) AS position ON true
WHERE mandate.outcome = 'confirmed'
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
      AND ((withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id)
        OR (withdrawal.scope = 'observation' AND withdrawal.external_id = position.position_key))
  )
  AND 2 = (
    SELECT count(DISTINCT notice.external_id)
    FROM ingestion.bodacc_mandate_notice AS proof
    JOIN ingestion.document AS notice ON notice.id = proof.document_id
    WHERE proof.batch_id = mandate.batch_id AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
          AND ((withdrawal.scope = 'document' AND withdrawal.external_id = notice.external_id)
            OR (withdrawal.scope = 'observation' AND withdrawal.external_id = notice.version))
    )
  );
