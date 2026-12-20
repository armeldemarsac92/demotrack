-- An adapter may supply the public edition key directly. Visibility still
-- requires a live proof and the same key must be honoured for withdrawals.
ALTER TABLE ingestion.document ADD COLUMN public_key text
    CHECK (public_key IS NULL OR (public_key ~ '^[A-Za-z0-9:_-]{1,128}$'
        AND starts_with(public_key, source || ':') AND right(public_key, 65) = ':' || sha256
        AND array_position(withdrawal_aliases, public_key) IS NOT NULL));

-- V stored the catalogue under its stable source identifier. N addressed
-- each edition by that identifier followed by the digest of the same bytes.
UPDATE ingestion.document d SET public_key = d.external_id || ':' || d.sha256,
    withdrawal_aliases = array_append(d.withdrawal_aliases, d.external_id || ':' || d.sha256)
WHERE d.external_id = 'ethics:catalogue' AND EXISTS (
    SELECT FROM ingestion.batch b JOIN ingestion.ethics_opinion_observation e ON e.batch_id = b.id
    WHERE b.document_id = d.id);

CREATE INDEX source_document_public_key_idx ON ingestion.document
    (coalesce(public_key, ingestion.legacy_public_document_key(source, external_id, version, sha256)) COLLATE "C",
     collected_at DESC, id DESC);
DROP INDEX ingestion.source_document_legacy_key_idx;

ALTER TABLE ingestion.ethics_opinion_observation ADD COLUMN IF NOT EXISTS publication_format text
    CHECK (publication_format IS NULL OR publication_format IN ('in_extenso', 'summary'));

ALTER TABLE knowledge.document_analysis_binding ADD COLUMN mobility_release boolean NOT NULL DEFAULT false;

CREATE TABLE knowledge.document_availability (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch(id),
    checked_at timestamptz NOT NULL,
    available boolean NOT NULL
);

-- A dated decision can have multiple official formats. Keep every reference in its
-- last published edition, including when a later catalogue omits the decision.
CREATE INDEX ethics_opinion_by_number_date ON ingestion.ethics_opinion_observation(opinion_number, opinion_on, batch_id);
CREATE VIEW read_model.opinion_record AS
SELECT opinion.observation_id, batch.source, batch.document_id, observed.external_id
FROM ingestion.ethics_opinion_observation opinion
JOIN ingestion.observation observed ON observed.id = opinion.observation_id
JOIN ingestion.batch batch ON batch.id = opinion.batch_id
JOIN knowledge.source_projection current ON current.source = batch.source
WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND (batch.revision = current.revision OR (batch.revision < current.revision
    AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = batch.id)
    AND NOT EXISTS (
        SELECT FROM ingestion.ethics_opinion_observation newer
        JOIN ingestion.batch revision ON revision.id = newer.batch_id
        WHERE (newer.opinion_number, newer.opinion_on) = (opinion.opinion_number, opinion.opinion_on)
          AND revision.source = batch.source AND revision.revision > batch.revision
          AND (revision.revision = current.revision OR revision.revision < current.revision
              AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = revision.id))
    )
    AND NOT EXISTS (
        SELECT FROM ingestion.batch revision
        JOIN ingestion.observation newer ON newer.batch_id = revision.id AND newer.external_id = observed.external_id
        WHERE revision.source = batch.source AND revision.revision > batch.revision
          AND (revision.revision = current.revision OR revision.revision < current.revision
              AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = revision.id))
    )
  ));

CREATE VIEW read_model.prevention_record AS
SELECT observation_id, source, document_id FROM read_model.recusal_record
UNION ALL
SELECT observation_id, source, document_id FROM read_model.opinion_record;

CREATE OR REPLACE VIEW read_model.prevention_proof AS
SELECT proof.id, proof.external_id, proof.kind, proof.locator, proof.assertion_kind, proof.document_references,
       record.source, record.document_id
FROM read_model.prevention_record record
JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = record.observation_id LIMIT 1
) proof ON true
WHERE NOT EXISTS (
      SELECT FROM ingestion.observation_withdrawal_key AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.recusal_reference_alias AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id AND proof.kind = 'recusal'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS hidden ON hidden.id = linked.document_id
      WHERE linked.observation_id = proof.id
  );

-- A restored production stock can already contain an admitted and published
-- response. Preserve its recorded release, without promoting qualification
-- captures or an attempt that had only created a private proposal.
DO $migration$
BEGIN
    IF to_regclass('ingestion.observation_visible_at_source') IS NOT NULL
       AND NOT starts_with(current_database(), 'demotrack_qualification_') THEN
        UPDATE knowledge.document_analysis_binding binding SET mobility_release = true
        FROM ingestion.batch b
        JOIN knowledge.scope_projection projected ON (projected.source, projected.scope, projected.revision) =
            (b.source, b.publication_scope, b.revision)
        WHERE binding.kind = 'hatvp-mobility-opinions' AND binding.admitted_batch_id = b.id
          AND binding.withdrawn_at IS NULL
          AND EXISTS (SELECT FROM ingestion.public_observation proof
                      WHERE proof.batch_id = b.id AND proof.kind = 'position')
          AND EXISTS (SELECT FROM events.event_journal event
                      JOIN events.consumer_receipts receipt ON receipt.event_id = event.event_id
                      WHERE event.import_id = b.id);
    END IF;
END;
$migration$;

-- Retire the bound reading for every key of its original catalogue edition
-- and the approved PDF digest, including keys known before this migration.
DO $migration$
DECLARE
    body text := pg_get_functiondef('knowledge.hatvp_analysis_withdrawal_matches(bigint,text,text,text,text,text,text)'::regprocedure);
BEGIN
    body := replace(body,
        'ingestion.document_withdrawal_keys(withdrawn_source, document.external_id, document.version, document.sha256)',
        'ingestion.edition_keys(withdrawn_source, document.external_id, document.version, document.sha256, document.url) || document.withdrawal_aliases || ARRAY[document.sha256]');
    EXECUTE replace(body, 'ARRAY[request_key, (SELECT reference_url', 'ARRAY[digest, request_key, (SELECT reference_url');
END;
$migration$;

-- A new HTML edition can confirm an unchanged PDF reference. The admission
-- still follows the exact approved document and the catalogue row that supplied it.
CREATE OR REPLACE FUNCTION ingestion.mobility_opinion_catalogue_witnesses(
    scope_key text, edition_id bigint, batch_revision bigint, opinion_date date)
RETURNS SETOF bigint LANGUAGE plpgsql STABLE ROWS 1 AS $$
BEGIN
    RETURN QUERY
    SELECT proof.id
    FROM ingestion.source_scope active
    JOIN ingestion.batch batch ON (batch.source, batch.publication_scope, batch.revision) =
        (active.source, active.scope, active.revision)
    JOIN ingestion.document pdf ON pdf.id = batch.document_id
    JOIN read_model.opinion_record entry ON entry.external_id = scope_key
    JOIN LATERAL (
        SELECT id, document_id FROM read_model.prevention_proof WHERE id = entry.observation_id LIMIT 1
    ) proof ON true
    JOIN ingestion.ethics_opinion_observation opinion ON opinion.observation_id = proof.id
    JOIN ingestion.document catalogue ON catalogue.id = proof.document_id
    WHERE (active.source, active.scope, active.revision, pdf.id) =
        ('hatvp-mobility-opinions', scope_key, batch_revision, edition_id)
      AND (opinion.opinion_on, opinion.reference_url) = (opinion_date, pdf.url)
      AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
                               'Création / reprise d''entreprise')
      AND pdf.producer = catalogue.producer AND pdf.license = catalogue.license
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = pdf.id)
      AND NOT EXISTS (SELECT FROM knowledge.document_availability WHERE batch_id = batch.id AND NOT available)
      AND (EXISTS (
          SELECT FROM knowledge.document_analysis_binding b
          JOIN ingestion.ethics_opinion_observation original ON original.observation_id = b.catalogue_observation_id
          JOIN ingestion.batch original_batch ON original_batch.id = original.batch_id
          JOIN ingestion.document original_catalogue ON original_catalogue.id = original_batch.document_id
          WHERE b.kind = batch.source AND b.request_key = scope_key AND b.document_sha256 = pdf.sha256
            AND b.withdrawn_at IS NULL
            AND (b.mobility_release OR starts_with(current_database(), 'demotrack_qualification_'))
            AND (b.admitted_batch_id = batch.id OR EXISTS (
                SELECT FROM knowledge.position_proof support
                JOIN ingestion.observation role ON role.id = support.observation_id
                WHERE role.batch_id = batch.id AND role.visibility = 'public'
                  AND support.admitted_batch_id = b.admitted_batch_id))
            AND (original.opinion_number, original.opinion_on, original.category, original.reference_url,
                 original_catalogue.producer, original_catalogue.license) =
                (opinion.opinion_number, opinion.opinion_on, opinion.category, opinion.reference_url,
                 catalogue.producer, catalogue.license)
      ) OR (
          -- The historical reader is retired. Its already projected public
          -- editions can keep their independent catalogue witness.
          to_regclass('ingestion.observation_visible_at_source') IS NOT NULL
          AND pdf.version LIKE 'rules:%' AND EXISTS (
              SELECT FROM knowledge.scope_projection projected
              JOIN events.event_journal event ON event.import_id = batch.id
              JOIN events.consumer_receipts receipt ON receipt.event_id = event.event_id
              WHERE (projected.source, projected.scope, projected.revision) =
                  (active.source, active.scope, active.revision)
          )
      ));
END;
$$;

CREATE OR REPLACE FUNCTION ingestion.mobility_opinion_scope_is_public(
    scope_key text, edition_id bigint, batch_revision bigint, opinion_date date)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (SELECT FROM ingestion.mobility_opinion_catalogue_witnesses(
        scope_key, edition_id, batch_revision, opinion_date));
$$;

DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT p.source, p.scope, p.revision, CASE WHEN p.source = 'hatvp-mobility-opinions' THEN EXISTS (
            SELECT FROM ingestion.batch b
            WHERE (b.source, b.publication_scope, b.revision) = (p.source, p.scope, p.revision)
              AND EXISTS (
                  SELECT FROM ingestion.observation o
                  WHERE o.batch_id = b.id AND o.visibility = 'public' AND o.kind = 'position'
                    AND ingestion.mobility_opinion_scope_is_public(p.scope, b.document_id, b.revision, o.observed_on)
                  OFFSET 0
              )
        ) ELSE p.visible END AS visible
        FROM (%s) p
        $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass, true), ';'));

    -- On fresh databases the base proof view has no mobility-specific guard.
    IF to_regclass('ingestion.observation_visible_at_source') IS NULL THEN
        EXECUTE format($view$
            CREATE OR REPLACE VIEW ingestion.public_observation AS
            SELECT proof.* FROM (%s) proof JOIN ingestion.batch b ON b.id = proof.batch_id
            WHERE CASE WHEN b.source = 'hatvp-mobility-opinions' THEN
                ingestion.mobility_opinion_scope_is_public(b.publication_scope, b.document_id, b.revision, proof.observed_on)
            ELSE true END
            $view$, rtrim(pg_get_viewdef('ingestion.public_observation'::regclass, true), ';'));
    END IF;
END;
$migration$;

-- A citation joins two independently published opinions, with a unique number
-- and date and the same explicitly named holder. The prior opinion is the
-- documentary witness, regardless of which PDF was collected first.
DO $migration$
BEGIN
    IF to_regclass('knowledge.mobility_opinion_catalogue_reference') IS NULL THEN
        CREATE VIEW knowledge.mobility_opinion_catalogue_reference AS
        SELECT e.batch_id, p.external_id AS scope, e.opinion_on, e.reference_url,
               replace(upper(e.opinion_number COLLATE "C"), '-A-', '-') AS number,
               'hatvp-mobility-opinion:' || replace(upper(e.opinion_number COLLATE "C"), '-A-', '-') || ':' ||
                   to_char(e.opinion_on, 'YYYY-MM-DD') AS reference_id
        FROM read_model.prevention_proof p
        JOIN ingestion.ethics_opinion_observation e ON e.observation_id = p.id
        WHERE p.source = 'ethics' AND p.assertion_kind = 'official_record'
          AND e.reference_url = ANY(p.document_references)
          AND e.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
                             'Création / reprise d''entreprise');

        CREATE FUNCTION read_model.mobility_opinion_subject_proof(proof_id bigint)
        RETURNS TABLE (entity_id uuid, normalized_name text, scope text, opinion_on date, number text,
                       reference_id text, catalogue_batch_id uuid, cited_references text[])
        LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
            SELECT person.entity_id, person.normalized_name, catalogue.scope, catalogue.opinion_on,
                   catalogue.number, catalogue.reference_id, catalogue.batch_id, named.document_references
            FROM read_model.published_identity person
            JOIN ingestion.public_observation named ON named.id = person.observation_id
            JOIN ingestion.batch batch ON batch.id = named.batch_id
            JOIN ingestion.document pdf ON pdf.id = batch.document_id
            JOIN knowledge.mobility_opinion_catalogue_reference catalogue
                ON (catalogue.scope, catalogue.opinion_on, catalogue.reference_url) =
                   (batch.publication_scope, named.observed_on, pdf.url)
            WHERE person.observation_id = proof_id AND person.kind = 'person' AND person.source = 'hatvp-mobility-opinions'
              AND named.assertion_kind = 'official_record' AND person.normalized_name <> ''
              AND person.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
        $$;

        CREATE VIEW knowledge.named_document_citation_candidate AS
        WITH citations AS (
            SELECT referenced.entity_id AS cited_id, citing.entity_id AS citing_id,
                   referenced.observation_id AS cited_proof, citing.observation_id AS citing_proof,
                   target.reference_id, target.scope AS cited_scope, origin.scope AS citing_scope
            FROM read_model.projected_identity citing
            JOIN ingestion.observation observation ON observation.id = citing.observation_id
            CROSS JOIN LATERAL unnest(observation.document_references) pointer(reference_id)
            JOIN knowledge.mobility_opinion_catalogue_reference catalogue USING (reference_id)
            JOIN read_model.projected_identity referenced ON referenced.source = citing.source
                AND referenced.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
                AND referenced.normalized_name = citing.normalized_name
            JOIN LATERAL read_model.mobility_opinion_subject_proof(citing.observation_id) origin
                ON origin.opinion_on > catalogue.opinion_on
            JOIN LATERAL read_model.mobility_opinion_subject_proof(referenced.observation_id) target
                ON (target.scope, target.reference_id) = (catalogue.scope, catalogue.reference_id)
            WHERE citing.kind = 'person' AND citing.source = 'hatvp-mobility-opinions'
              AND NOT EXISTS (
                  SELECT FROM knowledge.mobility_opinion_catalogue_reference other
                  WHERE other.reference_id = catalogue.reference_id AND other.scope <> catalogue.scope
              )
        )
        SELECT cited_id AS claimant_id, citing_id AS subject_id,
               cited_proof AS claim_observation_id, citing_proof AS decision_observation_id,
               reference_id, cited_scope AS canonical_scope, citing_scope AS alias_scope
        FROM citations;
    END IF;
END;
$migration$;

DO $migration$
BEGIN
    IF to_regclass('read_model.visible_named_document_citation_link') IS NULL THEN
        CREATE VIEW read_model.visible_named_document_citation_link AS
        SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
               candidate.method, candidate.rule_version, candidate.reference_id,
               candidate.claim_observation_id AS canonical_observation_id,
               candidate.decision_observation_id AS alias_observation_id
        FROM knowledge.identity_candidate candidate
        JOIN knowledge.named_document_citation_candidate proof ON proof.reference_id = candidate.reference_id
            AND (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id) IN (
                (proof.claim_observation_id, proof.decision_observation_id, proof.claimant_id, proof.subject_id),
                (proof.decision_observation_id, proof.claim_observation_id, proof.subject_id, proof.claimant_id)
            )
        WHERE (candidate.method, candidate.rule_version, candidate.state) = ('named_document_citation', 1, 'confirmed')
          AND NOT EXISTS (
              SELECT FROM (
                  SELECT canonical_id, alias_id FROM read_model.identified_person_link
                  UNION ALL SELECT canonical_id, alias_id FROM read_model.career_identity
                  UNION ALL SELECT canonical_id, alias_id FROM read_model.cited_assignment
              ) existing
              WHERE (existing.alias_id = candidate.subject_id AND existing.canonical_id <> candidate.claimant_id)
                 OR existing.alias_id = candidate.claimant_id OR existing.canonical_id = candidate.subject_id
          );
        EXECUTE format($view$
            CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
            SELECT * FROM (%s) prior UNION
            SELECT alias_id FROM read_model.visible_named_document_citation_link
            $view$, rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass, true), ';'));
        EXECUTE format($view$
            CREATE OR REPLACE VIEW read_model.search_alias AS
            SELECT * FROM (%s) prior UNION
            SELECT alias_id, canonical_id FROM read_model.visible_named_document_citation_link
            $view$, rtrim(pg_get_viewdef('read_model.search_alias'::regclass, true), ';'));
    END IF;
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.cited_identity AS
        SELECT * FROM (%s) prior UNION ALL
        SELECT canonical_id, alias_id, method, rule_version, reference_id,
               canonical_observation_id, alias_observation_id
        FROM read_model.visible_named_document_citation_link
        $view$, rtrim(pg_get_viewdef('read_model.cited_identity'::regclass, true), ';'));
END;
$migration$;

-- A surviving month-only witness cannot retain the precision of a withdrawn
-- day-level reading. Keep the two bounds with each independent witness.
ALTER TABLE knowledge.position_proof ADD COLUMN starts_precision text, ADD COLUMN ends_precision text,
    ADD COLUMN position_locator text, ADD COLUMN position_references text[], ADD COLUMN appointment_id text,
    ADD COLUMN holder_locator text, ADD COLUMN holder_references text[],
    ADD COLUMN organization_locator text, ADD COLUMN organization_references text[];
UPDATE knowledge.position_proof proof
SET starts_precision = coalesce(p.effective_from_precision, CASE WHEN proof.mandate THEN 'day' END),
    ends_precision = coalesce(p.effective_to_precision, CASE WHEN proof.mandate THEN 'day' END),
    position_locator = original.locator, position_references = original.document_references,
    holder_locator = holder.locator, holder_references = holder.document_references,
    organization_locator = organization.locator, organization_references = organization.document_references
FROM ingestion.observation current_position
JOIN ingestion.observation original ON original.external_id = current_position.external_id
JOIN ingestion.position_observation p ON p.observation_id = original.id
LEFT JOIN ingestion.observation holder ON (holder.batch_id, holder.external_id) = (p.batch_id, p.person_key)
LEFT JOIN ingestion.observation organization ON (organization.batch_id, organization.external_id) = (p.batch_id, p.organization_key)
WHERE current_position.id = proof.observation_id AND original.batch_id = proof.admitted_batch_id;

-- Each witness carries its own three verbatim locators and their references.
-- An identity can be supported by several exercises, including omitted ones.
CREATE FUNCTION knowledge.mobility_position_citations(import_id uuid)
RETURNS TABLE (observation_id bigint, locator text, document_references text[])
LANGUAGE sql STABLE AS $$
    SELECT cited.id, citation.locator, citation.refs
    FROM ingestion.position_observation p
    JOIN ingestion.observation role ON role.id = p.observation_id AND role.visibility = 'public'
    JOIN knowledge.position_proof proof ON proof.observation_id = p.observation_id
    CROSS JOIN LATERAL (VALUES
        (role.external_id, proof.position_locator, proof.position_references),
        (p.person_key, proof.holder_locator, proof.holder_references),
        (p.organization_key, proof.organization_locator, proof.organization_references)
    ) AS citation(key, locator, refs)
    JOIN ingestion.observation cited ON (cited.batch_id, cited.external_id) = (p.batch_id, citation.key)
    WHERE p.batch_id = import_id AND cited.visibility = 'public'
      AND proof.position_locator IS NOT NULL AND proof.holder_locator IS NOT NULL AND proof.organization_locator IS NOT NULL;
$$;

CREATE FUNCTION knowledge.refresh_mobility_citations(import_id uuid)
RETURNS void LANGUAGE sql AS $$
    UPDATE ingestion.observation o SET visibility = 'restricted'
    WHERE o.batch_id = import_id AND o.visibility = 'public' AND NOT EXISTS (
        SELECT FROM knowledge.mobility_position_citations(import_id) citation WHERE citation.observation_id = o.id);

    WITH citations AS (
        SELECT proof.observation_id, string_agg(DISTINCT proof.locator, E'\n' ORDER BY proof.locator) AS locator,
               coalesce(array_agg(DISTINCT ref ORDER BY ref) FILTER (WHERE ref IS NOT NULL), '{}') AS refs
        FROM knowledge.mobility_position_citations(import_id) proof
        LEFT JOIN LATERAL unnest(proof.document_references) AS ref ON true
        GROUP BY proof.observation_id
    )
    UPDATE ingestion.observation o SET locator = c.locator, document_references = c.refs
    FROM citations c WHERE o.id = c.observation_id
      AND (o.locator, o.document_references) IS DISTINCT FROM (c.locator, c.refs);
$$;

CREATE OR REPLACE FUNCTION knowledge.link_position_proofs(import_id uuid, previous_revision bigint, approved jsonb)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    WITH incoming AS (
        SELECT o.id, o.external_id, b.source, b.publication_scope, d.sha256
        FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
        JOIN ingestion.observation o ON o.batch_id = b.id
        WHERE b.id = import_id AND o.kind = 'position' AND o.visibility = 'public'
    )
    INSERT INTO knowledge.position_proof (observation_id, admitted_batch_id, starts, ends, mandate, starts_precision, ends_precision,
        position_locator, position_references, appointment_id, holder_locator, holder_references, organization_locator, organization_references)
    SELECT i.id, import_id, a.starts, a.ends, coalesce(a.mandate, false), a.starts_precision, a.ends_precision,
           a.position_locator, a.position_references, a.appointment_id, a.holder_locator, a.holder_references, a.organization_locator, a.organization_references
    FROM incoming i JOIN jsonb_to_recordset(approved) AS a(id text, starts date, ends date, mandate boolean,
        starts_precision text, ends_precision text, position_locator text, position_references text[], appointment_id text,
        holder_locator text, holder_references text[], organization_locator text, organization_references text[]) ON a.id = i.external_id
    UNION ALL
    SELECT i.id, coalesce(proof.admitted_batch_id, b.id),
           CASE WHEN proof.observation_id IS NULL THEN p.effective_from ELSE proof.starts END,
           CASE WHEN proof.observation_id IS NULL THEN p.effective_to ELSE proof.ends END,
           coalesce(proof.mandate, p.mandate_basis IS NOT NULL),
           CASE WHEN proof.observation_id IS NULL THEN p.effective_from_precision ELSE proof.starts_precision END,
           CASE WHEN proof.observation_id IS NULL THEN p.effective_to_precision ELSE proof.ends_precision END,
           CASE WHEN proof.observation_id IS NULL THEN o.locator ELSE proof.position_locator END,
           CASE WHEN proof.observation_id IS NULL THEN o.document_references ELSE proof.position_references END,
           proof.appointment_id,
           CASE WHEN proof.observation_id IS NULL THEN holder.locator ELSE proof.holder_locator END,
           CASE WHEN proof.observation_id IS NULL THEN holder.document_references ELSE proof.holder_references END,
           CASE WHEN proof.observation_id IS NULL THEN organization.locator ELSE proof.organization_locator END,
           CASE WHEN proof.observation_id IS NULL THEN organization.document_references ELSE proof.organization_references END
    FROM incoming i JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) =
        (i.source, i.publication_scope, previous_revision)
    JOIN ingestion.document d ON d.id = b.document_id AND d.sha256 = i.sha256
    JOIN ingestion.observation o ON o.batch_id = b.id AND o.external_id = i.external_id AND o.visibility = 'public'
    JOIN ingestion.position_observation p ON p.observation_id = o.id
    JOIN ingestion.observation holder ON (holder.batch_id, holder.external_id) = (p.batch_id, p.person_key)
    JOIN ingestion.observation organization ON (organization.batch_id, organization.external_id) = (p.batch_id, p.organization_key)
    LEFT JOIN knowledge.position_proof proof ON proof.observation_id = o.id
    WHERE EXISTS (SELECT FROM knowledge.document_analysis_binding binding
                  WHERE binding.admitted_batch_id = coalesce(proof.admitted_batch_id, b.id) AND binding.withdrawn_at IS NULL);

    PERFORM knowledge.refresh_mobility_citations(import_id);
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawn_mandate() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected record;
    offices text[];
    replaced bigint[];
BEGIN
    IF EXISTS (SELECT FROM knowledge.document_analysis_binding
               WHERE admitted_batch_id = OLD.admitted_batch_id AND withdrawn_at IS NULL) THEN
        RETURN NULL;
    END IF;
    FOR affected IN
        SELECT DISTINCT b.id, b.source, b.publication_scope, b.revision
        FROM knowledge.position_proof lost
        JOIN ingestion.observation o ON o.id = lost.observation_id
        JOIN ingestion.batch b ON b.id = o.batch_id
        WHERE lost.admitted_batch_id = OLD.admitted_batch_id
    LOOP
        DELETE FROM knowledge.position_proof p USING ingestion.observation o
        WHERE p.admitted_batch_id = OLD.admitted_batch_id AND p.observation_id = o.id AND o.batch_id = affected.id;

        WITH dates AS (
            SELECT p.observation_id, max(proof.starts) AS starts, max(proof.ends) AS ends,
                   bool_or(proof.mandate) AS mandate,
                   (array_agg(proof.starts_precision ORDER BY CASE proof.starts_precision
                       WHEN 'day' THEN 0 WHEN 'month' THEN 1 WHEN 'year' THEN 2 ELSE 3 END))[1] AS starts_precision,
                   (array_agg(proof.ends_precision ORDER BY CASE proof.ends_precision
                       WHEN 'day' THEN 0 WHEN 'month' THEN 1 WHEN 'year' THEN 2 ELSE 3 END))[1] AS ends_precision
            FROM ingestion.position_observation p JOIN knowledge.position_proof proof USING (observation_id)
            WHERE p.batch_id = affected.id GROUP BY p.observation_id
        )
        UPDATE ingestion.position_observation p
        SET effective_from = d.starts, effective_to = d.ends,
            effective_from_precision = d.starts_precision, effective_to_precision = d.ends_precision,
            mandate_basis = CASE WHEN d.mandate AND (p.effective_from, p.effective_to) = (d.starts, d.ends) THEN p.mandate_basis END,
            mandate_role = CASE WHEN d.mandate AND (p.effective_from, p.effective_to) = (d.starts, d.ends) THEN p.mandate_role END,
            mandate_authorities = CASE WHEN d.mandate AND (p.effective_from, p.effective_to) = (d.starts, d.ends) THEN p.mandate_authorities END
        FROM dates d WHERE d.observation_id = p.observation_id
          AND ((p.effective_from, p.effective_to) IS DISTINCT FROM (d.starts, d.ends)
               OR (p.effective_from_precision, p.effective_to_precision) IS DISTINCT FROM (d.starts_precision, d.ends_precision)
               OR (p.mandate_basis IS NOT NULL AND NOT d.mandate));

        PERFORM knowledge.refresh_mobility_citations(affected.id);

        -- The exercise may survive the loss of the one witness citing its appointment.
        WITH surviving AS MATERIALIZED (
            SELECT a.observation_id, a.office, array_agg(DISTINCT proof.appointment_id)
                FILTER (WHERE proof.appointment_id IS NOT NULL AND o.visibility = 'public') AS refs
            FROM ingestion.observation o JOIN ingestion.assignment_proof a ON a.observation_id = o.id
            LEFT JOIN knowledge.position_proof proof USING (observation_id)
            WHERE o.batch_id = affected.id
            GROUP BY a.observation_id, a.office
        ), pruned AS (
            UPDATE ingestion.assignment_proof a SET refs = s.refs FROM surviving s
            WHERE a.observation_id = s.observation_id AND s.refs IS NOT NULL AND NOT a.refs <@ s.refs
        ), lost AS (
            DELETE FROM ingestion.assignment_proof a USING surviving s
            WHERE a.observation_id = s.observation_id AND s.refs IS NULL
        ), retired AS (
            DELETE FROM knowledge.reconciliation_candidate_evidence c USING surviving s
            WHERE c.observation_id = s.observation_id AND c.visibility_scope = 'public'
              AND c.block_kind = 'cited-assignment' AND c.target_kind = 'assignment'
              AND NOT (c.block_value::jsonb ->> 1 = ANY(coalesce(s.refs, '{}')))
            RETURNING c.observation_id, s.office
        )
        SELECT array_agg(DISTINCT office), array_agg(DISTINCT observation_id) INTO offices, replaced FROM retired;
        PERFORM knowledge.reconcile_assignments(offices, replaced);

        IF EXISTS (SELECT FROM knowledge.scope_projection
                   WHERE (source, scope, revision) = (affected.source, affected.publication_scope, affected.revision)) THEN
            PERFORM read_model.refresh_scoped_graph_edges(affected.source, affected.revision, affected.revision);
        END IF;
        IF affected.id <> OLD.admitted_batch_id THEN
            PERFORM knowledge.reconcile_mandates(ARRAY[affected.id]);
        END IF;
    END LOOP;
    PERFORM knowledge.reconcile_mandates(ARRAY[NEW.admitted_batch_id]);
    RETURN NULL;
END;
$$;
