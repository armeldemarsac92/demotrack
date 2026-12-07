CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_proof AS
SELECT published.canonical_id, published.alias_id, xml.actor_key,
       published.canonical_observation_id, actor.locator AS canonical_locator,
       actor_document.id AS canonical_document_id, actor_document.sha256 AS canonical_sha256, actor_document.url AS canonical_url,
       published.alias_observation_id, person.locator AS alias_locator,
       published.declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export_document.id AS export_document_id, export_document.sha256 AS export_sha256, export_document.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM knowledge.hatvp_parliament_identity_link AS published
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.active_hatvp_parliament_xml_proof
    WHERE (id, xml_document_id) = (published.reference_id, published.xml_document_id)
      AND valid_until > transaction_timestamp() LIMIT 1
) AS xml
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = published.declaration_observation_id
    AND (declaration.provider_id, declaration.provider_version) = (xml.declaration_id, xml.declaration_version)
JOIN ingestion.batch AS export ON export.id = declaration.batch_id AND export.source = 'hatvp' AND export.publication_scope = ''
JOIN ingestion.source AS active_export ON (active_export.key, active_export.revision) = (export.source, export.revision)
JOIN knowledge.source_projection AS projected_export ON (projected_export.source, projected_export.revision) = (export.source, export.revision)
JOIN ingestion.document AS export_document ON export_document.id = export.document_id
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = published.declaration_observation_id LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = published.alias_observation_id AND batch_id = export.id LIMIT 1
) AS person
CROSS JOIN LATERAL (
    SELECT locator, batch_id FROM ingestion.public_observation WHERE id = published.canonical_observation_id LIMIT 1
) AS actor
JOIN ingestion.batch AS actor_batch ON actor_batch.id = actor.batch_id
JOIN ingestion.source AS active_actor ON (active_actor.key, active_actor.revision) = (actor_batch.source, actor_batch.revision)
JOIN knowledge.source_projection AS projected_actor ON (projected_actor.source, projected_actor.revision) = (actor_batch.source, actor_batch.revision)
JOIN ingestion.document AS actor_document ON actor_document.id = actor_batch.document_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ANY(CASE actor_batch.source WHEN 'senat' THEN ARRAY['senat', 'senat-votes']
          ELSE ARRAY['assemblee', 'assemblee-archives', 'assemblee-votes'] END)
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (xml.actor_key, split_part(xml.actor_key, ':', 3), 'canonical:person:' || xml.actor_key)
) AND NOT EXISTS (
    SELECT FROM (
        SELECT 1 FROM ingestion.active_hatvp_parliament_xml_proof AS competing
        WHERE (competing.declaration_id, competing.declaration_version) = (xml.declaration_id, xml.declaration_version)
          AND (competing.actor_key, competing.dossier_url) <> (xml.actor_key, xml.dossier_url)
        LIMIT 1
    ) AS conflict
) AND (actor_batch.source <> 'assemblee-archives' OR NOT EXISTS (
    SELECT FROM ingestion.source AS accepted WHERE accepted.key = 'assemblee' AND accepted.revision > 0
      AND NOT EXISTS (SELECT FROM knowledge.source_projection AS projection
          WHERE (projection.source, projection.revision) = (accepted.key, accepted.revision))
));
