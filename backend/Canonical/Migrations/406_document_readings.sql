-- Keep a single paid envelope. Per-edition bindings retain provenance when passages are identical.
ALTER TABLE knowledge.document_analysis_attempt
    ADD COLUMN anchored_facts jsonb CHECK (anchored_facts IS NULL OR
        (response_json IS NOT NULL AND jsonb_typeof(anchored_facts) = 'array'));

-- A purged result cannot be replayed. A submission of unknown outcome must still exclude a second charge.
DROP INDEX knowledge.document_analysis_selected_attempt;
CREATE UNIQUE INDEX document_analysis_selected_attempt ON knowledge.document_analysis_attempt (reuse_key)
    WHERE status IN ('submission_started', 'outcome_unknown')
       OR (status = 'response_received' AND (payload_redacted_at IS NULL OR origin_kind <> 'document-facts'));

DO $$
DECLARE
    historical text;
BEGIN
    SELECT pg_get_expr(conbin, conrelid) INTO STRICT historical
    FROM pg_constraint WHERE conrelid = 'knowledge.document_analysis_binding'::regclass
      AND conname = 'document_analysis_binding_source_reference';
    ALTER TABLE knowledge.document_analysis_binding DROP CONSTRAINT document_analysis_binding_source_reference;
    EXECUTE format($check$
        ALTER TABLE knowledge.document_analysis_binding ADD CONSTRAINT document_analysis_binding_source_reference
        CHECK (CASE WHEN request_key ~ '^reading:[0-9a-f]{64}$' THEN
            catalogue_observation_id IS NULL AND input_document_id IS NOT NULL AND input_document_id = input_revision
            AND document_aliases IS NOT NULL AND cardinality(document_aliases) > 0
            AND array_position(document_aliases, NULL) IS NULL AND array_position(document_aliases, '') IS NULL
        ELSE %s END)
        $check$, historical);
END;
$$;

-- Compatibility is based on the exact text and permitted use. Locators and retirement keys remain edition-specific.
CREATE FUNCTION ingestion.reading_content_key(source text, input jsonb) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT encode(sha256(convert_to(jsonb_build_array(source, input -> 'Authorization',
        input -> 'Destination', input -> 'Passages')::text, 'UTF8')), 'hex');
$$;

CREATE INDEX document_reading_source_idx ON ingestion.document (source)
    WHERE analysis_input ->> 'Contract' = 'document-v1';

CREATE VIEW ingestion.document_reading_key AS
SELECT d.id, d.source, d.sha256, d.analysis_input,
       encode(sha256(convert_to(d.analysis_input::text, 'UTF8')), 'hex') AS input_sha256,
       ingestion.document_withdrawal_keys(d.source, d.external_id, d.version, d.sha256)
           || ARRAY[d.url, d.sha256] AS document_keys
FROM ingestion.document AS d
WHERE d.analysis_input ->> 'Contract' = 'document-v1';

-- Adapt the two historical retirement journals at the source boundary.
CREATE VIEW ingestion.document_reading_restriction AS
SELECT d.source, d.id
FROM ingestion.document_reading_key AS d
JOIN ingestion.withdrawal AS w ON w.source = d.source
WHERE (w.scope = 'document' AND w.external_id = ANY(d.document_keys))
   OR (d.analysis_input -> 'Aliases') ? (w.scope || ':' || w.external_id);

DO $$
BEGIN
    IF to_regclass('ingestion.withdrawal_group') IS NOT NULL THEN
        CREATE VIEW ingestion.legacy_reading_restriction AS
        SELECT d.source, d.id
        FROM ingestion.document_reading_key AS d
        JOIN ingestion.withdrawal_group AS w ON w.source = d.source
        WHERE EXISTS (
            SELECT FROM jsonb_array_elements(d.analysis_input -> 'Groups') AS member
            WHERE member ->> 'GroupKey' = w.group_key
              AND array_position(w.retained_keys, member ->> 'MemberKey') IS NULL)
        UNION ALL
        SELECT d.source, d.id
        FROM ingestion.jorf_removed_nominal_object AS r
        JOIN ingestion.batch AS b ON b.id = r.batch_id
        JOIN ingestion.document_reading_key AS d ON d.source = b.source
        WHERE (d.analysis_input -> 'Aliases') ? ('document:' || r.object_id)
          AND b.edition_order >= coalesce((d.analysis_input ->> 'EditionOrder')::timestamp, '-infinity')
        UNION ALL
        SELECT d.source, d.id FROM ingestion.document_reading_key AS d
        WHERE d.analysis_input ? 'ArchiveVersion'
          AND ingestion.jorf_stock_observation_is_withdrawn(d.analysis_input ->> 'ArchiveVersion',
              d.analysis_input ->> 'ArchiveSha256', (d.analysis_input ->> 'PublishedOn')::date);
    ELSE
        CREATE VIEW ingestion.legacy_reading_restriction AS SELECT source, id FROM ingestion.document WHERE false;
    END IF;
END;
$$;

CREATE VIEW ingestion.available_document_reading AS
SELECT d.* FROM ingestion.document_reading_key AS d
WHERE jsonb_typeof(d.analysis_input -> 'Groups') = 'array'
  AND jsonb_typeof(d.analysis_input -> 'Aliases') = 'array'
  AND NOT EXISTS (SELECT FROM ingestion.document_reading_restriction WHERE id = d.id)
  AND NOT EXISTS (SELECT FROM ingestion.legacy_reading_restriction WHERE id = d.id);

CREATE FUNCTION knowledge.bind_document_reading(attempt uuid, document bigint, request text)
RETURNS boolean LANGUAGE sql AS $$
    INSERT INTO knowledge.document_analysis_binding AS b (attempt_id, kind, request_key, input_revision,
        documentary_generation, document_sha256, document_version, input_document_id, document_aliases)
    SELECT attempt, d.source, 'reading:' || request, d.id, 0, d.sha256, doc.version, d.id, d.document_keys
    FROM ingestion.available_document_reading AS d JOIN ingestion.document AS doc ON doc.id = d.id
    WHERE d.id = document
    ON CONFLICT ON CONSTRAINT document_analysis_binding_identity DO UPDATE SET bound_at = b.bound_at
        WHERE b.withdrawn_at IS NULL
    RETURNING true;
$$;

CREATE FUNCTION knowledge.retire_document_reading() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected uuid[];
BEGIN
    IF NEW.analysis_input IS NOT NULL THEN
        RAISE EXCEPTION 'A corrected capture needs a new document version';
    END IF;
    WITH retired AS (
        UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
        WHERE input_document_id = OLD.id AND withdrawn_at IS NULL AND starts_with(request_key, 'reading:')
        RETURNING attempt_id
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM retired;

    PERFORM id FROM knowledge.document_analysis_attempt WHERE id = ANY(affected)
        ORDER BY id FOR NO KEY UPDATE;
    UPDATE knowledge.document_analysis_attempt AS a
    SET request_json = NULL, response_json = NULL, validation_reason = NULL,
        payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
    WHERE a.id = ANY(affected) AND a.payload_redacted_at IS NULL
      AND NOT EXISTS (SELECT FROM knowledge.document_analysis_binding AS b
                      WHERE b.attempt_id = a.id AND b.withdrawn_at IS NULL);
    RETURN NEW;
END;
$$;

CREATE TRIGGER retire_document_reading
    BEFORE UPDATE OF analysis_input ON ingestion.document FOR EACH ROW
    WHEN (OLD.analysis_input ->> 'Contract' = 'document-v1' AND OLD.analysis_input IS DISTINCT FROM NEW.analysis_input)
    EXECUTE FUNCTION knowledge.retire_document_reading();

CREATE FUNCTION knowledge.withdraw_document_reading() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    changed_source text := to_jsonb(NEW) ->> 'source';
BEGIN
    IF changed_source IS NULL THEN
        SELECT source INTO changed_source FROM ingestion.batch WHERE id = NEW.batch_id;
    END IF;
    UPDATE ingestion.document SET analysis_input = NULL WHERE id IN (
        SELECT id FROM ingestion.document_reading_restriction WHERE source = changed_source
        UNION ALL SELECT id FROM ingestion.legacy_reading_restriction WHERE source = changed_source);
    RETURN NEW;
END;
$$;

CREATE TRIGGER withdraw_document_reading
    AFTER INSERT ON ingestion.withdrawal FOR EACH ROW EXECUTE FUNCTION knowledge.withdraw_document_reading();
DO $$
BEGIN
    IF to_regclass('ingestion.withdrawal_group') IS NOT NULL THEN
        CREATE TRIGGER withdraw_group_reading AFTER INSERT OR UPDATE OF retained_keys ON ingestion.withdrawal_group
            FOR EACH ROW EXECUTE FUNCTION knowledge.withdraw_document_reading();
        CREATE TRIGGER withdraw_provider_reading AFTER INSERT ON ingestion.jorf_removed_nominal_object
            FOR EACH ROW EXECUTE FUNCTION knowledge.withdraw_document_reading();
    END IF;
END;
$$;

CREATE FUNCTION knowledge.redact_document_facts() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.anchored_facts := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER redact_document_facts
    BEFORE UPDATE OF payload_redacted_at ON knowledge.document_analysis_attempt
    FOR EACH ROW WHEN (NEW.payload_redacted_at IS NOT NULL AND NEW.anchored_facts IS NOT NULL)
    EXECUTE FUNCTION knowledge.redact_document_facts();
