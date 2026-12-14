-- When a retired reading is also the original source of a typed observation, the
-- non-model proof must disappear too. Any surviving support was already relinked in 410.
CREATE FUNCTION knowledge.restrict_linked_reading() RETURNS trigger LANGUAGE plpgsql AS $scope$
DECLARE
    affected uuid[];
BEGIN
    WITH changed AS (
        UPDATE ingestion.observation AS o SET visibility = 'restricted'
        FROM ingestion.observation_document AS link
        WHERE link.document_id = OLD.id AND link.observation_id = o.id AND o.visibility = 'public'
        RETURNING o.batch_id
    )
    SELECT array_agg(DISTINCT batch_id) INTO affected FROM changed;
    IF affected IS NOT NULL AND OLD.analysis_input ? 'ArticleId' THEN
        PERFORM knowledge.reconcile_mandates(affected, 'observation', OLD.analysis_input ->> 'ArticleId');
    END IF;
    RETURN NEW;
END;
$scope$;

CREATE TRIGGER restrict_linked_reading AFTER UPDATE OF analysis_input ON ingestion.document
    FOR EACH ROW WHEN (OLD.analysis_input ->> 'Contract' = 'document-v1' AND NEW.analysis_input IS NULL)
    EXECUTE FUNCTION knowledge.restrict_linked_reading();

-- The restored schema already has the official suppression journal and the year ranges.
-- Give a new database the same inputs to the withdrawal path installed in 406.
DO $$
BEGIN
    IF to_regclass('ingestion.jorf_removed_nominal_object') IS NULL THEN
        CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text,
            document_version text, digest text) RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $keys$
            SELECT ARRAY[document_key] || ARRAY(
                SELECT 'jorf:' || digest || ':rules:' || n FROM generate_series(7, 26) AS v(n)
                WHERE document_source = 'jorf');
        $keys$;

        CREATE TABLE ingestion.jorf_removed_nominal_object (
            batch_id uuid NOT NULL REFERENCES ingestion.batch(id),
            object_kind text NOT NULL,
            object_id text NOT NULL,
            PRIMARY KEY (batch_id, object_kind, object_id),
            CHECK ((object_kind IN ('text_structure', 'text_version') AND object_id ~ '^JORFTEXT[0-9]{12}$')
                OR (object_kind = 'article' AND object_id ~ '^JORFARTI[0-9]{12}$'))
        );
        CREATE INDEX jorf_removed_object_idx ON ingestion.jorf_removed_nominal_object (object_id, batch_id);

        CREATE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
        RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $year$
            SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
                SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:(?:[1-9]|1[0-9]|2[0-6])$') AS match(parts)
                WHERE match.parts[1] = digest
                  AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                      AND coalesce(match.parts[3], match.parts[2])::integer
            );
        $year$;

        CREATE OR REPLACE VIEW ingestion.legacy_reading_restriction AS
        SELECT d.source, d.id FROM ingestion.jorf_removed_nominal_object AS r
        JOIN ingestion.batch AS b ON b.id = r.batch_id
        JOIN ingestion.document_reading_key AS d ON d.source = b.source
        WHERE (d.analysis_input -> 'Aliases') ? ('document:' || r.object_id)
          AND b.edition_order >= coalesce((d.analysis_input ->> 'EditionOrder')::timestamp, '-infinity')
        UNION ALL
        SELECT d.source, d.id FROM ingestion.document_reading_key AS d
        JOIN ingestion.withdrawal AS w ON w.source = d.source AND w.scope = 'document'
        WHERE d.source = 'jorf' AND d.analysis_input ? 'ArchiveVersion'
          AND starts_with(w.external_id, 'jorf:' || (d.analysis_input ->> 'ArchiveSha256') || ':year:')
          AND ingestion.jorf_stock_withdrawal_applies(w.external_id, d.analysis_input ->> 'ArchiveVersion',
              d.analysis_input ->> 'ArchiveSha256', (d.analysis_input ->> 'PublishedOn')::date);

        CREATE TRIGGER withdraw_provider_reading AFTER INSERT ON ingestion.jorf_removed_nominal_object
            FOR EACH ROW EXECUTE FUNCTION knowledge.withdraw_document_reading();

        -- An explicit withdrawal can predate the stock or year rule.
        UPDATE ingestion.document SET analysis_input = NULL WHERE id IN (
            SELECT id FROM ingestion.legacy_reading_restriction WHERE source = 'jorf'
            UNION ALL SELECT id FROM ingestion.document_reading_restriction WHERE source = 'jorf');
    END IF;
END;
$$;
