-- The equality below attests the same pair on each side. Expose the
-- decision keys so a request for one pair restricts the ledger before the
-- lateral lookup, including through the compatibility views.
CREATE OR REPLACE VIEW read_model.filing_identity_proof AS
SELECT accepted.canonical_id, accepted.alias_id, i.actor_key,
       i.canonical_observation_id, i.canonical_locator, i.canonical_document_id,
       roster.sha256 AS canonical_sha256, roster.url AS canonical_url,
       i.alias_observation_id, i.alias_locator, i.declaration_observation_id, i.declaration_locator,
       i.declaration_id, i.declaration_version, i.export_document_id,
       publication.sha256 AS export_sha256, publication.url AS export_url,
       accepted.reference_id, i.dossier_url, i.index_document_id, catalogue.external_id AS index_document_key,
       i.index_locator, catalogue.sha256 AS index_sha256, catalogue.url AS index_url, i.index_observed_at,
       i.statement_document_id AS xml_document_id, statement.external_id AS xml_document_key,
       statement.sha256 AS xml_sha256, statement.url AS xml_url,
       i.identifier_locator AS xml_uuid_locator, i.version_locator AS xml_version_locator,
       i.proved_at, i.valid_until
FROM knowledge.current_filing_evidence accepted
CROSS JOIN LATERAL (
    SELECT * FROM knowledge.filing_inputs
    WHERE reference_id = accepted.reference_id
      AND (canonical_id, alias_id, canonical_observation_id, alias_observation_id, declaration_observation_id,
           statement_document_id, index_document_id) =
          (accepted.canonical_id, accepted.alias_id, accepted.canonical_observation_id, accepted.alias_observation_id,
           accepted.declaration_observation_id, accepted.xml_document_id, accepted.index_document_id)
      AND has_mandate
    LIMIT 1
) i
JOIN ingestion.document roster ON roster.id = i.canonical_document_id
JOIN ingestion.document publication ON publication.id = i.export_document_id
JOIN ingestion.document catalogue ON catalogue.id = i.index_document_id
JOIN ingestion.document statement ON statement.id = i.statement_document_id
WHERE accepted.state = 'confirmed';
