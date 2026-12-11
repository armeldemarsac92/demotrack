CREATE FUNCTION ingestion.hatvp_parliament_xml_withdrawal_keys(
    document_key text, xml_filename text, digest text, declaration_id text, declaration_version text
) RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[document_key, 'hatvp:parliament-references:' || xml_filename || ':' || digest,
                 declaration_id, 'hatvp:parliament-tuple:' || declaration_id || ':' || declaration_version];
$$;

CREATE OR REPLACE VIEW ingestion.active_hatvp_parliament_xml_proof AS
SELECT reference.id, reference.actor_key, reference.dossier_url, reference.xml_filename, reference.last_index_id,
       reference.active_since, reference.check_revision, reference.checked_at, reference.next_check_at, reference.outcome,
       reference.xml_document_id, reference.proved_at, reference.valid_until, reference.index_locator,
       reference.index_observed_at, reference.index_document_key, reference.index_sha256, reference.index_url,
       xml.declaration_id, xml.declaration_version,
       document.external_id AS xml_document_key, document.sha256 AS xml_sha256, document.url AS xml_url
FROM ingestion.active_hatvp_parliament_reference AS reference
JOIN ingestion.hatvp_parliament_xml_proof AS xml
    ON (xml.reference_id, xml.document_id) = (reference.id, reference.xml_document_id)
JOIN ingestion.document AS document ON document.id = xml.document_id
    AND document.source = 'hatvp-parliament-proofs'
WHERE reference.proved_at >= reference.active_since
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal
      WHERE withdrawal.source IN ('hatvp-parliament-proofs', 'hatvp') AND withdrawal.scope = 'document'
        AND withdrawal.external_id = ANY(ingestion.hatvp_parliament_xml_withdrawal_keys(
            document.external_id, reference.xml_filename, document.sha256, xml.declaration_id, xml.declaration_version))
  );
