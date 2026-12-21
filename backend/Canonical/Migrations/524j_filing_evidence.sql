-- Each directory entry names a registration, never a pair of people. A
-- statement linked to that entry can be verified before or after either person.
CREATE TABLE ingestion.filing_catalogue (
    catalogue_key text PRIMARY KEY CHECK (btrim(catalogue_key) <> ''),
    document_id bigint NOT NULL UNIQUE REFERENCES ingestion.document,
    observed_at timestamptz NOT NULL
);

CREATE TABLE ingestion.filing_entry (
    index_document_id bigint NOT NULL REFERENCES ingestion.document,
    reference_id text NOT NULL CHECK (btrim(reference_id) <> ''),
    person_authority text NOT NULL CHECK (btrim(person_authority) <> ''),
    person_identifier text NOT NULL CHECK (btrim(person_identifier) <> ''),
    filing_authority text NOT NULL CHECK (btrim(filing_authority) <> ''),
    dossier_url text NOT NULL CHECK (btrim(dossier_url) <> ''),
    locator text NOT NULL CHECK (btrim(locator) <> ''),
    PRIMARY KEY (index_document_id, reference_id)
);
CREATE INDEX filing_entry_dossier ON ingestion.filing_entry (filing_authority, dossier_url);

CREATE TABLE ingestion.filing_document (
    reference_id text NOT NULL CHECK (btrim(reference_id) <> ''),
    document_id bigint NOT NULL REFERENCES ingestion.document,
    filing_id text NOT NULL CHECK (btrim(filing_id) <> ''),
    version text NOT NULL CHECK (btrim(version) <> ''),
    identifier_locator text NOT NULL CHECK (btrim(identifier_locator) <> ''),
    version_locator text NOT NULL CHECK (btrim(version_locator) <> ''),
    PRIMARY KEY (reference_id, document_id)
);
CREATE INDEX filing_document_edition ON ingestion.filing_document (filing_id, version);

CREATE TABLE ingestion.filing_check (
    reference_id text PRIMARY KEY,
    index_document_id bigint NOT NULL REFERENCES ingestion.document,
    active_since timestamptz NOT NULL,
    document_id bigint,
    proved_at timestamptz,
    valid_until timestamptz,
    FOREIGN KEY (reference_id, document_id) REFERENCES ingestion.filing_document DEFERRABLE INITIALLY DEFERRED,
    CHECK ((document_id IS NULL) = (proved_at IS NULL) AND (document_id IS NULL) = (valid_until IS NULL))
);
CREATE INDEX filing_expiry ON ingestion.filing_check (valid_until) WHERE valid_until IS NOT NULL;

-- Native withdrawal aliases can govern more than one document or register.
-- They are bound at acquisition, including aliases reported by another publisher.
CREATE TABLE ingestion.filing_withdrawal_key (
    document_id bigint NOT NULL REFERENCES ingestion.document,
    reference_id text NOT NULL,
    source text NOT NULL,
    scope text NOT NULL CHECK (scope IN ('observation','document')),
    external_id text NOT NULL CHECK (btrim(external_id) <> ''),
    PRIMARY KEY (document_id, reference_id, source, scope, external_id)
);
CREATE INDEX filing_withdrawal_lookup ON ingestion.filing_withdrawal_key (source, scope, external_id);

CREATE VIEW ingestion.restricted_filing_piece AS
SELECT DISTINCT k.document_id, k.reference_id
FROM ingestion.withdrawal w JOIN ingestion.filing_withdrawal_key k USING (source, scope, external_id);

CREATE TABLE ingestion.registration_withdrawal_channel (
    authority text NOT NULL,
    source text NOT NULL,
    PRIMARY KEY (authority, source)
);
CREATE VIEW ingestion.restricted_registration AS
SELECT channel.authority, w.external_id
FROM ingestion.withdrawal w JOIN ingestion.registration_withdrawal_channel channel USING (source)
WHERE w.scope = 'observation';

-- Compare the exact delivery of a queue entry, not just its reference. The
-- empty key represents a change of edition that may remove many entries.
CREATE TABLE knowledge.filing_recheck (
    reference_id text PRIMARY KEY,
    collection_origin text CHECK (collection_origin IN ('scheduled_collection', 'manual_import'))
);

CREATE FUNCTION knowledge.queue_filing_check() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    key text := '';
BEGIN
    IF TG_ARGV[0] = 'reference' THEN key := NEW.reference_id; END IF;
    INSERT INTO knowledge.filing_recheck AS pending (reference_id, collection_origin)
    VALUES (key, nullif(current_setting('demotrack.proof_collection_origin', true), ''))
    ON CONFLICT (reference_id) DO UPDATE SET collection_origin =
        CASE WHEN pending.collection_origin = EXCLUDED.collection_origin THEN EXCLUDED.collection_origin END;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.pending_declaration_checks() RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_object_agg(reference_id, xmin::text) FROM knowledge.filing_recheck;
$$;
CREATE OR REPLACE FUNCTION knowledge.complete_declaration_checks(snapshot jsonb) RETURNS void
LANGUAGE sql STRICT AS $$
    DELETE FROM knowledge.filing_recheck WHERE snapshot ->> reference_id = xmin::text;
$$;
CREATE OR REPLACE FUNCTION knowledge.next_declaration_expiry(started timestamptz) RETURNS timestamptz
LANGUAGE sql STABLE STRICT AS $$
    SELECT min(valid_until) FROM ingestion.filing_check WHERE valid_until > started;
$$;
