-- A field reading advances the source counter without replacing the complete XML.
CREATE OR REPLACE FUNCTION ingestion.require_current_hatvp_mapping() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
    mapping_pattern constant text := '^declarations[.]xml:v([1-9][0-9]{0,8})(?::[0-9a-f]{64})?$';
    current_mapping integer;
    incoming_mapping integer;
BEGIN
    SELECT substring(document.version FROM mapping_pattern)::integer
    INTO current_mapping
    FROM ingestion.batch AS batch
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE batch.source = NEW.source AND batch.publication_scope = ''
    ORDER BY batch.revision DESC LIMIT 1;

    SELECT substring(document.version FROM mapping_pattern)::integer
    INTO incoming_mapping
    FROM ingestion.document AS document WHERE document.id = NEW.document_id;

    IF current_mapping > coalesce(incoming_mapping, 0) THEN
        RAISE EXCEPTION 'Ce collecteur utilise une version antérieure du format de lecture HATVP.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE VIEW read_model.interest AS
SELECT interest.observation_id, filing.person_id, detail.interest_kind, detail.issuer_name,
       detail.capital_percentage, detail.share_count, detail.valuation_euro,
       filing.source, filing.revision, filing.document_id,
       filing.provider_id, filing.provider_version, filing.filed_value, filing.filed_precision
FROM knowledge.interest AS interest
CROSS JOIN LATERAL (
    SELECT person_id, source, revision, document_id, provider_id, provider_version, filed_value, filed_precision
    FROM read_model.declaration
    WHERE observation_id = interest.declaration_observation_id AND source = 'hatvp'
    LIMIT 1
) AS filing
JOIN ingestion.interest_observation AS detail ON detail.observation_id = interest.observation_id
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
) AS evidence
JOIN ingestion.person_observation AS declarant ON (declarant.batch_id, declarant.source_entity_id)
    = (detail.batch_id, detail.person_key)
JOIN read_model.projected_identity AS subject ON subject.entity_id = filing.person_id
    AND subject.observation_id = declarant.observation_id
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = subject.observation_id LIMIT 1
) AS subject_evidence
WHERE NOT EXISTS (SELECT FROM knowledge.superseded_edition AS newer
                  WHERE (newer.source, newer.revision) = (filing.source, filing.revision));

-- The collective mandate journal arrived after document readings on a new database.
DO $migration$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_trigger WHERE tgrelid = 'ingestion.withdrawal_group'::regclass
                   AND tgname = 'withdraw_group_reading') THEN
        EXECUTE format($view$
            CREATE OR REPLACE VIEW ingestion.legacy_reading_restriction AS
            %s
            UNION ALL
            SELECT d.source, d.id
            FROM ingestion.document_reading_key d
            JOIN ingestion.withdrawal_group w ON w.source = d.source
            WHERE EXISTS (
                SELECT FROM jsonb_array_elements(d.analysis_input -> 'Groups') AS member
                WHERE member ->> 'GroupKey' = w.group_key
                  AND array_position(w.retained_keys, member ->> 'MemberKey') IS NULL)
        $view$, rtrim(pg_get_viewdef('ingestion.legacy_reading_restriction'::regclass), E'; \n'));

        CREATE TRIGGER withdraw_group_reading AFTER INSERT OR UPDATE OF retained_keys ON ingestion.withdrawal_group
            FOR EACH ROW EXECUTE FUNCTION knowledge.withdraw_document_reading();
    END IF;
END
$migration$;

-- After review the XML is the evidence. Multiple facts can cite one field.
-- Redacting a private response must not retire every other approved fact it contains.
ALTER TABLE knowledge.document_support
    DROP CONSTRAINT document_support_original_observation_id_fkey,
    ADD FOREIGN KEY (original_observation_id) REFERENCES ingestion.observation(id),
    ADD COLUMN reviewed_field_id bigint,
    ADD FOREIGN KEY (source, reviewed_field_id) REFERENCES ingestion.document(source, id),
    ADD CHECK (reviewed_field_id IS NULL OR (source = 'hatvp' AND original_observation_id IS NOT NULL
                                             AND reviewed_field_id <> document_id));

-- A withdrawal can arrive before approval, or an import can try another authorization
-- for the same field later. Neither should retain the text of the withdrawn item.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW ingestion.document_reading_restriction AS
        %s
        UNION ALL
        SELECT field.source, field.id FROM knowledge.document_support AS retired
        JOIN ingestion.document AS captured ON captured.id = retired.reviewed_field_id
        JOIN ingestion.document AS field ON (field.source, field.sha256, field.external_id) =
            (captured.source, captured.sha256, captured.external_id)
        WHERE retired.withdrawn_at IS NOT NULL AND field.analysis_input ->> 'Contract' = 'document-v1'
    $view$, rtrim(pg_get_viewdef('ingestion.document_reading_restriction'::regclass), E'; \n'));
END
$migration$;

CREATE TRIGGER redact_reviewed_field AFTER INSERT OR UPDATE OF withdrawn_at ON knowledge.document_support
    FOR EACH ROW WHEN (NEW.reviewed_field_id IS NOT NULL AND NEW.withdrawn_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.withdraw_document_reading();

-- V5 can also be withdrawn through its newly assigned proof key.
CREATE FUNCTION knowledge.redact_legacy_role() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    former_key text;
BEGIN
    SELECT o.external_id INTO former_key FROM ingestion.observation o
    JOIN ingestion.document d ON d.id = NEW.reviewed_field_id
    WHERE o.id = NEW.original_observation_id AND d.version = 'analysis-input:hatvp-declaration-roles-v1';
    IF FOUND THEN
        PERFORM knowledge.redact_hatvp_declaration_analysis('observation', former_key);
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER redact_legacy_role AFTER UPDATE OF withdrawn_at ON knowledge.document_support
    FOR EACH ROW WHEN (NEW.reviewed_field_id IS NOT NULL AND OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.redact_legacy_role();

-- Even after the private input has been erased, a later withdrawal of the original
-- filing, mandate group, or field must still reach all its public citations.
CREATE FUNCTION knowledge.retire_reviewed_fields() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    requested text;
BEGIN
    IF TG_TABLE_NAME = 'withdrawal' THEN
        requested := NEW.scope || ':' || NEW.external_id;
    END IF;
    UPDATE knowledge.document_support AS s SET withdrawn_at = transaction_timestamp(), approved = NULL
    WHERE s.source = NEW.source AND s.reviewed_field_id IS NOT NULL AND s.withdrawn_at IS NULL
      AND (requested = ANY(s.aliases)
           OR s.document_id IN (SELECT id FROM ingestion.withdrawn_document)
           OR EXISTS (
               SELECT FROM ingestion.observation_exclusion_group member
               JOIN ingestion.withdrawal_group guard ON (guard.source, guard.group_key) = (s.source, member.group_key)
               WHERE member.observation_id = s.original_observation_id
                 AND NOT member.member_key = ANY(guard.retained_keys)));
    RETURN NEW;
END;
$$;

CREATE TRIGGER retire_reviewed_fields AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'hatvp') EXECUTE FUNCTION knowledge.retire_reviewed_fields();
CREATE TRIGGER retire_reviewed_group AFTER INSERT OR UPDATE OF retained_keys ON ingestion.withdrawal_group
    FOR EACH ROW WHEN (NEW.source = 'hatvp') EXECUTE FUNCTION knowledge.retire_reviewed_fields();

-- Only individually released supports from a public declaration can leave qualification.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT p.source, p.scope, p.revision, p.visible OR CASE
            WHEN p.source = 'hatvp' AND starts_with(p.scope, 'reading:') THEN EXISTS (
                SELECT FROM ingestion.batch b
                JOIN ingestion.observation o ON o.batch_id = b.id
                JOIN knowledge.document_support s ON (s.source, s.scope, s.external_id) =
                    (b.source, b.publication_scope, o.external_id)
                WHERE (b.source, b.publication_scope, b.revision) = (p.source, p.scope, p.revision)
                  AND s.original_observation_id IS NOT NULL AND s.withdrawn_at IS NULL
                  AND o.visibility = 'public' AND s.reviewed_field_id IS NOT NULL)
            ELSE false END AS visible
        FROM (%s) p
    $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass), E'; \n'));
END
$migration$;

-- Each XML locator remains an independent proof of a shared conclusion.
ALTER TABLE knowledge.document_support DROP CONSTRAINT document_support_document_id_fact_key_key;
CREATE UNIQUE INDEX document_support_unreviewed_key ON knowledge.document_support(document_id, fact_key)
    WHERE reviewed_field_id IS NULL;

-- Apply the same exclusions to direct evidence and graph edges on both schemas.
-- A surviving fragment keeps its own verified text after a sibling is retired.
-- Keep this set out of the plan of every lookup of a public person or document.
CREATE FUNCTION knowledge.hidden_declaration_positions() RETURNS SETOF bigint
LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
    SELECT collective.id
    FROM knowledge.document_support s
    JOIN ingestion.observation origin ON origin.id = s.original_observation_id
    JOIN ingestion.position_observation former ON former.observation_id = origin.id
    JOIN ingestion.batch b ON b.source = s.source AND b.publication_scope = ''
    CROSS JOIN LATERAL (
        SELECT origin.external_id
        UNION ALL
        SELECT external_id FROM ingestion.observation_withdrawal_key
        WHERE observation_id = origin.id AND scope = 'observation' AND starts_with(external_id, 'hatvp:position:')
    ) keys
    CROSS JOIN LATERAL (
        SELECT id FROM ingestion.observation
        WHERE (batch_id, external_id) = (b.id, keys.external_id)
        LIMIT 1
    ) collective
    JOIN ingestion.position_observation item ON item.observation_id = collective.id
        AND (item.title = former.title OR keys.external_id <> origin.external_id)
    WHERE s.source = 'hatvp' AND s.withdrawn_at IS NOT NULL;
$$;

DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW ingestion.public_observation AS
        SELECT evidence.* FROM (%s) evidence
        WHERE evidence.kind <> 'position' OR evidence.id NOT IN (
            SELECT * FROM knowledge.hidden_declaration_positions()
        )
    $view$, rtrim(pg_get_viewdef('ingestion.public_observation'::regclass), E'; \n'));
END
$migration$;

-- Keep each surviving proof addressable, including in the graph writer.
-- Only a still public, equivalent native role can represent a reviewed declaration.
CREATE OR REPLACE VIEW read_model.secondary_document_position AS
SELECT observation_id, primary_observation_id
FROM (
    SELECT reviewed.id AS observation_id,
           first_value(coalesce(native.observation_id, reviewed.id)) OVER (
               PARTITION BY s.source, s.scope, s.fact_key
               ORDER BY native.observation_id NULLS LAST, s.admitted_at, s.external_id
           ) AS primary_observation_id
    FROM knowledge.document_support s
    JOIN knowledge.scope_projection p ON (p.source, p.scope) = (s.source, s.scope)
    JOIN ingestion.batch b ON (b.source, b.revision) = (p.source, p.revision)
    JOIN ingestion.public_observation reviewed ON (reviewed.batch_id, reviewed.external_id) = (b.id, s.external_id)
    JOIN ingestion.position_observation detail ON detail.observation_id = reviewed.id
    LEFT JOIN LATERAL (
        SELECT origin.observation_id
        FROM read_model.supported_position origin
        JOIN ingestion.position_observation item USING (observation_id)
        LEFT JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id)
            = (item.batch_id, item.organization_key)
        WHERE s.reviewed_field_id IS NOT NULL AND origin.observation_id = s.original_observation_id
          AND origin.title = detail.title
          AND employer.display_name IS NOT DISTINCT FROM s.approved ->> 'Organization'
          AND (item.effective_from, item.effective_from_precision, item.effective_to, item.effective_to_precision)
              IS NOT DISTINCT FROM
              (detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision)
        LIMIT 1
    ) native ON true
    WHERE s.withdrawn_at IS NULL
) ranked
WHERE observation_id <> primary_observation_id;
