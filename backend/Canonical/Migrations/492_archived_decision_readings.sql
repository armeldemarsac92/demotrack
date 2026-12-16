-- V already binds its single-article answers to the captured edition.
-- Keep every other historical contract, including the shared reading keys.
DO $$
DECLARE
    historical text;
BEGIN
    SELECT pg_get_expr(conbin, conrelid) INTO STRICT historical
    FROM pg_constraint WHERE conrelid = 'knowledge.document_analysis_binding'::regclass
      AND conname = 'document_analysis_binding_source_reference';
    IF strpos(historical, '''jorf''') = 0 THEN
        ALTER TABLE knowledge.document_analysis_binding DROP CONSTRAINT document_analysis_binding_source_reference;
        EXECUTE format($check$
            ALTER TABLE knowledge.document_analysis_binding ADD CONSTRAINT document_analysis_binding_source_reference
            CHECK (CASE WHEN kind = 'jorf' AND document_version = 'measure-article:1' THEN
                catalogue_observation_id IS NULL AND input_document_id IS NOT NULL AND input_document_id = input_revision
                AND document_aliases IS NOT NULL AND cardinality(document_aliases) > 0
                AND array_position(document_aliases, NULL) IS NULL AND array_position(document_aliases, '') IS NULL
            ELSE %s END)
        $check$, historical);
    END IF;
END;
$$;

-- Expose the historical withdrawal keys to the same retirement journals.
-- These interpreted answers have no Groups, so are never raw reading jobs.
CREATE OR REPLACE VIEW ingestion.document_reading_key AS
SELECT d.id, d.source, d.sha256, d.analysis_input,
       encode(sha256(convert_to(d.analysis_input::text, 'UTF8')), 'hex') AS input_sha256,
       ingestion.document_withdrawal_keys(d.source, d.external_id, d.version, d.sha256)
           || ARRAY[d.url, d.sha256] AS document_keys
FROM ingestion.document AS d
WHERE d.analysis_input ->> 'Contract' = 'document-v1'
UNION ALL
SELECT d.id, d.source, d.sha256,
       jsonb_set(d.analysis_input - 'Groups', '{Aliases}',
           (SELECT jsonb_agg('document:' || alias) FROM jsonb_array_elements_text(d.analysis_input -> 'Aliases') alias)),
       d.sha256, ARRAY[d.external_id, d.url, d.sha256] || ARRAY(SELECT jsonb_array_elements_text(d.analysis_input -> 'Aliases'))
FROM ingestion.document d
WHERE d.version = 'analysis-input:measure-article:1' AND d.analysis_input IS NOT NULL
  AND d.analysis_input ->> 'Contract' IS DISTINCT FROM 'document-v1';

CREATE OR REPLACE FUNCTION knowledge.retire_document_reading() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected uuid[];
BEGIN
    IF NEW.analysis_input IS NOT NULL THEN
        RAISE EXCEPTION 'A corrected capture needs a new document version';
    END IF;
    WITH retired AS (
        UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
        WHERE input_document_id = OLD.id AND withdrawn_at IS NULL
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

CREATE OR REPLACE TRIGGER retire_document_reading
    BEFORE UPDATE OF analysis_input ON ingestion.document FOR EACH ROW
    WHEN ((OLD.analysis_input ->> 'Contract' = 'document-v1' OR OLD.version = 'analysis-input:measure-article:1' AND OLD.analysis_input IS NOT NULL)
          AND OLD.analysis_input IS DISTINCT FROM NEW.analysis_input)
    EXECUTE FUNCTION knowledge.retire_document_reading();

-- A private input is not the public document of a decision. Link the
-- exact binding (including its generation), leaving the edition unchanged.
ALTER TABLE knowledge.document_analysis_binding
    ADD COLUMN binding_id uuid NOT NULL DEFAULT gen_random_uuid() UNIQUE;
ALTER TABLE ingestion.nominal_decision_observation
    ADD COLUMN analysis_binding_id uuid REFERENCES knowledge.document_analysis_binding(binding_id);
CREATE INDEX nominal_decision_binding ON ingestion.nominal_decision_observation (analysis_binding_id)
    WHERE analysis_binding_id IS NOT NULL;

CREATE FUNCTION knowledge.retire_answer_observations() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected record;
    bindings uuid[];
    pending_only boolean := TG_TABLE_NAME = 'enrichment_request';
BEGIN
    IF pending_only THEN
        SELECT array_agg(binding_id) INTO bindings FROM knowledge.document_analysis_binding
        WHERE (kind, request_key, input_revision, documentary_generation) =
            (OLD.kind, OLD.request_key, OLD.input_revision, OLD.documentary_generation)
          AND withdrawn_at IS NULL;
        IF bindings IS NULL THEN RETURN NULL; END IF;
    ELSE
        bindings := ARRAY[OLD.binding_id];
    END IF;
    -- A new generation prevents a pending publication. Only an explicit
    -- withdrawal invalidates a decision already made public.
    FOR affected IN
        SELECT n.batch_id, array_agg(n.observation_id) || array_agg(p.observation_id) AS ids
        FROM ingestion.nominal_decision_observation n
        JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (n.batch_id, n.person_key)
        WHERE n.analysis_binding_id = ANY(bindings)
          AND (NOT pending_only OR NOT EXISTS (
              SELECT FROM knowledge.nominal_decision k WHERE k.observation_id = n.observation_id))
        GROUP BY n.batch_id
    LOOP
        PERFORM ingestion.supersede_observations(affected.batch_id, affected.ids);
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE TRIGGER retire_answer_observations AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL AND NEW.input_document_id IS NOT NULL)
    EXECUTE FUNCTION knowledge.retire_answer_observations();
CREATE TRIGGER retire_pending_answer AFTER UPDATE OF documentary_generation, input_revision, documentary_input, outcome
    ON knowledge.enrichment_request FOR EACH ROW
    WHEN (OLD.outcome = 'analysis-ready' AND
        (OLD.documentary_generation, OLD.input_revision, OLD.documentary_input, OLD.outcome)
        IS DISTINCT FROM (NEW.documentary_generation, NEW.input_revision, NEW.documentary_input, NEW.outcome))
    EXECUTE FUNCTION knowledge.retire_answer_observations();
CREATE TRIGGER retire_deleted_answer AFTER DELETE ON knowledge.enrichment_request
    FOR EACH ROW WHEN (OLD.outcome = 'analysis-ready') EXECUTE FUNCTION knowledge.retire_answer_observations();

-- Restrictions can predate the compatibility reader.
UPDATE ingestion.document SET analysis_input = NULL
WHERE version = 'analysis-input:measure-article:1' AND analysis_input IS NOT NULL AND id IN (
    SELECT id FROM ingestion.document_reading_restriction
    UNION ALL SELECT id FROM ingestion.legacy_reading_restriction);

-- A replay changes the support set, not the mapping revision of the daily edition.
CREATE FUNCTION ingestion.jorf_daily_reader(version text) RETURNS integer
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT substring(version FROM '^rules:([0-9]{1,9}):daily(:readings:[0-9a-f]{64})?$')::integer;
$$;

CREATE OR REPLACE FUNCTION ingestion.pending_jorf_daily_issues(reader integer)
RETURNS TABLE (archive text, edition_order timestamp, outcome text, last_checked_at timestamptz, first_check boolean)
LANGUAGE sql STABLE AS $$
    SELECT issue.archive, issue.edition_order, issue.outcome, issue.last_checked_at,
           coalesce(issue.last_checked_mapping_revision, 0) < reader
    FROM ingestion.collection_jorf_daily_issue issue
    WHERE issue.outcome NOT IN ('withdrawn', 'covered-by-stock')
      AND issue.archive = 'JORF_' || to_char(issue.edition_order, 'YYYYMMDD-HH24MISS') || '.tar.gz'
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal w
          WHERE w.source = 'jorf' AND w.scope = 'document'
            AND w.external_id IN (issue.archive, 'https://echanges.dila.gouv.fr/OPENDATA/JORF/' || issue.archive))
      AND NOT EXISTS (
          SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
          WHERE b.source = 'jorf' AND b.edition_order = issue.edition_order AND d.external_id = issue.archive
            AND (ingestion.jorf_daily_reader(d.version) >= reader
                 OR EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)));
$$;
