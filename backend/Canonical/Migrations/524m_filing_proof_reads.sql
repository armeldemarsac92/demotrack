-- Preserve the ledger and the foreign keys on the two exact editions,
-- including the early receipts without a recorded index number.
DO $foreign_keys$
DECLARE
    name text;
BEGIN
    FOR name IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'knowledge.hatvp_parliament_decision_evidence'::regclass
          AND confrelid IN ('ingestion.hatvp_parliament_index_entry'::regclass,
                            'ingestion.hatvp_parliament_xml_proof'::regclass)
    LOOP
        EXECUTE format('ALTER TABLE knowledge.hatvp_parliament_decision_evidence DROP CONSTRAINT %I', name);
    END LOOP;
END
$foreign_keys$;

ALTER TABLE knowledge.hatvp_parliament_decision_evidence RENAME TO filing_identity_evidence;
ALTER TABLE knowledge.filing_identity_evidence
    ADD FOREIGN KEY (index_document_id, reference_id) REFERENCES ingestion.filing_entry,
    ADD FOREIGN KEY (reference_id, xml_document_id) REFERENCES ingestion.filing_document;
CREATE VIEW knowledge.hatvp_parliament_decision_evidence AS SELECT * FROM knowledge.filing_identity_evidence;

ALTER VIEW knowledge.hatvp_parliament_active_decision_evidence RENAME TO current_filing_evidence;
CREATE VIEW knowledge.hatvp_parliament_active_decision_evidence AS SELECT * FROM knowledge.current_filing_evidence;

-- Resolve the four documents and their locators only for recorded observations.
-- Changing a catalogue, a statement or the attribution invalidates the old read.
CREATE VIEW read_model.filing_identity_proof AS
SELECT i.canonical_id, i.alias_id, i.actor_key,
       i.canonical_observation_id, i.canonical_locator, i.canonical_document_id,
       roster.sha256 AS canonical_sha256, roster.url AS canonical_url,
       i.alias_observation_id, i.alias_locator, i.declaration_observation_id, i.declaration_locator,
       i.declaration_id, i.declaration_version, i.export_document_id,
       publication.sha256 AS export_sha256, publication.url AS export_url,
       i.reference_id, i.dossier_url, i.index_document_id, catalogue.external_id AS index_document_key,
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

CREATE FUNCTION read_model.filing_proofs_for_pair(person uuid, declarant uuid)
RETURNS SETOF read_model.filing_identity_proof
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY SELECT * FROM read_model.filing_identity_proof
    WHERE (canonical_id, alias_id) = (person, declarant);
END;
$$;

-- Legacy readers, including the archive's publication adapter, get the
-- exact same evidence. The former decision functions are no longer callable.
CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_link_evidence AS
SELECT * FROM read_model.filing_identity_proof;
DROP FUNCTION knowledge.recheck_provider_links(text);
DROP FUNCTION knowledge.recheck_declaration_links(text, uuid[]);
DROP VIEW read_model.hatvp_parliament_identity_candidate;
DROP FUNCTION knowledge.hatvp_parliament_filing_name_matches(text, text);

CREATE OR REPLACE VIEW read_model.disputed_filing AS
SELECT DISTINCT author.entity_id FROM knowledge.filing_author author
JOIN knowledge.filing_dossier USING (filing_authority, filing_id, version)
WHERE dossier_url IS NULL;

CREATE FUNCTION read_model.filing_url(observation bigint)
RETURNS text LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT dossier_url FROM knowledge.filing_author author
    JOIN knowledge.filing_dossier USING (filing_authority, filing_id, version)
    WHERE author.declaration_observation_id = observation;
$$;

-- Legacy calls without an issuer cannot distinguish two catalogues carrying
-- the same local version. In that case withhold the link.
CREATE OR REPLACE FUNCTION read_model.declaration_url(provider_id text, provider_version text)
RETURNS text LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT min(dossier_url) FROM knowledge.filing_dossier
    WHERE (filing_id, version) = (provider_id, provider_version)
    HAVING count(*) = 1;
$$;
