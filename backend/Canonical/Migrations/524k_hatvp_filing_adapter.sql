-- Adapter for the parliamentary directory. Convert the native actor key, index
-- and statement *separately*. No identity, candidate or decision is consulted.
INSERT INTO ingestion.registration_withdrawal_channel VALUES
    ('assemblee','assemblee'), ('assemblee','assemblee-archives'), ('assemblee','assemblee-votes'),
    ('senat','senat'), ('senat','senat-votes');

CREATE FUNCTION ingestion.map_hatvp_entry(index_id bigint, entry_id text, actor_key text, dossier text, locator text)
RETURNS void LANGUAGE sql AS $$
    WITH added AS (
        INSERT INTO ingestion.filing_entry (
            index_document_id, reference_id, person_authority, person_identifier, filing_authority, dossier_url, locator)
        VALUES ($1, $2, split_part($3, ':', 1), split_part($3, ':', 3), 'hatvp', $4, $5)
        ON CONFLICT DO NOTHING RETURNING *
    )
    INSERT INTO ingestion.filing_withdrawal_key (document_id, reference_id, source, scope, external_id)
    SELECT a.index_document_id, a.reference_id, origin, item.scope, item.key
    FROM added a JOIN ingestion.document d ON d.id = a.index_document_id
    CROSS JOIN unnest(ARRAY[d.source, 'hatvp']) origin
    CROSS JOIN LATERAL (VALUES
        ('document', d.external_id), ('document', d.sha256), ('document', d.url),
        ('observation', a.reference_id), ('observation', $3), ('observation', 'canonical:person:' || $3)
    ) item(scope, key)
    ON CONFLICT DO NOTHING;
$$;

CREATE FUNCTION ingestion.map_hatvp_documents(entry_id text, piece_id bigint)
RETURNS void LANGUAGE sql AS $$
    WITH added AS (
        INSERT INTO ingestion.filing_document (
            reference_id, document_id, filing_id, version, identifier_locator, version_locator)
        SELECT reference_id, document_id, declaration_id, declaration_version,
               '/declaration/uuid', '/declaration/declarationVersion'
        FROM ingestion.hatvp_parliament_xml_proof
        WHERE (entry_id IS NULL OR reference_id = entry_id) AND (piece_id IS NULL OR document_id = piece_id)
          AND EXISTS (SELECT FROM ingestion.document d WHERE d.id = document_id AND d.source = 'hatvp-parliament-proofs')
        RETURNING *
    )
    INSERT INTO ingestion.filing_withdrawal_key (document_id, reference_id, source, scope, external_id)
    SELECT a.document_id, a.reference_id, origin, 'document', item
    FROM added a JOIN ingestion.document d ON d.id = a.document_id
    JOIN ingestion.hatvp_parliament_reference r ON r.id = a.reference_id
    CROSS JOIN unnest(ARRAY[d.source, 'hatvp']) origin
    CROSS JOIN LATERAL unnest(ARRAY[d.external_id, d.sha256, d.url,
        'hatvp:parliament-references:' || r.xml_filename || ':' || d.sha256,
        a.filing_id, 'hatvp:parliament-tuple:' || a.filing_id || ':' || a.version]) item
    ON CONFLICT DO NOTHING;
$$;

DO $entries$
BEGIN
    PERFORM ingestion.map_hatvp_entry(e.index_id, e.reference_id, r.actor_key, r.dossier_url, e.locator)
    FROM ingestion.hatvp_parliament_index_entry e JOIN ingestion.hatvp_parliament_reference r ON r.id = e.reference_id;
END
$entries$;
SELECT ingestion.map_hatvp_documents(NULL, NULL);
INSERT INTO ingestion.filing_check
SELECT id, last_index_id, active_since, xml_document_id, proved_at, valid_until
FROM ingestion.hatvp_parliament_reference;
INSERT INTO ingestion.filing_catalogue
SELECT i.source, i.document_id, i.observed_at
FROM ingestion.hatvp_parliament_index i JOIN ingestion.document d ON d.id = i.document_id
WHERE d.source = i.source AND d.url = 'https://www.hatvp.fr/livraison/opendata/liste.csv';

-- A restored database may already have checks waiting for a delivery.
DO $migration$
BEGIN
    IF to_regclass('knowledge.hatvp_parliament_recheck') IS NOT NULL THEN
        DROP TRIGGER IF EXISTS hatvp_parliament_catalogue_publication ON ingestion.hatvp_parliament_index;
        DROP TRIGGER IF EXISTS hatvp_parliament_reference_publication ON ingestion.hatvp_parliament_reference;
        INSERT INTO knowledge.filing_recheck
        SELECT coalesce(reference_id, ''), collection_origin FROM knowledge.hatvp_parliament_recheck;
        DELETE FROM knowledge.hatvp_parliament_recheck;
    END IF;
END
$migration$;

-- New deliveries, including another publisher, share the same queue.
CREATE TRIGGER filing_catalogue_change AFTER INSERT OR UPDATE OF document_id ON ingestion.filing_catalogue
    FOR EACH ROW EXECUTE FUNCTION knowledge.queue_filing_check('catalogue');
CREATE TRIGGER filing_check_change AFTER INSERT OR UPDATE ON ingestion.filing_check
    FOR EACH ROW EXECUTE FUNCTION knowledge.queue_filing_check('reference');
CREATE TRIGGER filing_entry_change AFTER INSERT ON ingestion.filing_entry
    FOR EACH ROW EXECUTE FUNCTION knowledge.queue_filing_check('reference');

CREATE FUNCTION ingestion.read_hatvp_entry() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM ingestion.map_hatvp_entry(NEW.index_id, NEW.reference_id, r.actor_key, r.dossier_url, NEW.locator)
    FROM ingestion.hatvp_parliament_reference r WHERE r.id = NEW.reference_id;
    RETURN NEW;
END;
$$;
CREATE TRIGGER map_entry AFTER INSERT ON ingestion.hatvp_parliament_index_entry
    FOR EACH ROW EXECUTE FUNCTION ingestion.read_hatvp_entry();

CREATE FUNCTION ingestion.read_hatvp_document() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM ingestion.map_hatvp_documents(NEW.reference_id, NEW.document_id);
    RETURN NEW;
END;
$$;
CREATE TRIGGER map_document AFTER INSERT ON ingestion.hatvp_parliament_xml_proof
    FOR EACH ROW EXECUTE FUNCTION ingestion.read_hatvp_document();

CREATE FUNCTION ingestion.read_hatvp_catalogue() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM ingestion.document WHERE id = NEW.document_id AND source = NEW.source
        AND url = 'https://www.hatvp.fr/livraison/opendata/liste.csv') THEN
        RAISE EXCEPTION 'Invalid catalogue provenance';
    END IF;
    INSERT INTO ingestion.filing_catalogue AS current VALUES (NEW.source, NEW.document_id, NEW.observed_at)
    ON CONFLICT (catalogue_key) DO UPDATE SET document_id = EXCLUDED.document_id, observed_at = EXCLUDED.observed_at;
    RETURN NEW;
END;
$$;
CREATE TRIGGER map_catalogue AFTER INSERT OR UPDATE OF document_id, observed_at ON ingestion.hatvp_parliament_index
    FOR EACH ROW EXECUTE FUNCTION ingestion.read_hatvp_catalogue();

CREATE FUNCTION ingestion.read_hatvp_check() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO ingestion.filing_check AS current
    VALUES (NEW.id, NEW.last_index_id, NEW.active_since, NEW.xml_document_id, NEW.proved_at, NEW.valid_until)
    ON CONFLICT (reference_id) DO UPDATE SET index_document_id = EXCLUDED.index_document_id,
        active_since = EXCLUDED.active_since, document_id = EXCLUDED.document_id,
        proved_at = EXCLUDED.proved_at, valid_until = EXCLUDED.valid_until
    WHERE current.* IS DISTINCT FROM EXCLUDED.*;
    RETURN NEW;
END;
$$;
CREATE TRIGGER map_check AFTER INSERT OR UPDATE OF last_index_id, active_since, xml_document_id, proved_at, valid_until
    ON ingestion.hatvp_parliament_reference FOR EACH ROW EXECUTE FUNCTION ingestion.read_hatvp_check();

ANALYZE ingestion.filing_entry;
ANALYZE ingestion.filing_check;
ANALYZE ingestion.filing_document;
ANALYZE ingestion.filing_withdrawal_key;
