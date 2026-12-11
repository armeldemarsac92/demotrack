ALTER TABLE ingestion.collection_jorf_daily_issue
    DROP CONSTRAINT collection_jorf_daily_issue_outcome_check,
    ADD CONSTRAINT collection_jorf_daily_issue_outcome_check
        CHECK (outcome IN ('announced', 'invalid-edition', 'archive-unavailable', 'withdrawn', 'covered-by-stock'));

CREATE TABLE ingestion.jorf_removed_nominal_object (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    object_kind text NOT NULL,
    object_id text NOT NULL,
    PRIMARY KEY (batch_id, object_kind, object_id),
    CHECK (
        (object_kind IN ('text_structure', 'text_version') AND object_id ~ '^JORFTEXT[0-9]{12}$')
        OR (object_kind = 'article' AND object_id ~ '^JORFARTI[0-9]{12}$')
    )
);

CREATE INDEX jorf_removed_nominal_object_lookup_idx
    ON ingestion.jorf_removed_nominal_object (object_id, object_kind, batch_id);
CREATE INDEX nominal_decision_person_proof_idx
    ON ingestion.nominal_decision_observation (batch_id, person_key);
CREATE INDEX nominal_decision_government_article_idx
    ON ingestion.nominal_decision_observation USING gin (government_act_article_ids) WHERE government_act_silent;

-- Provider editions, rather than ingestion revisions, order removals and republications.
-- At the same edition a removal wins, including after an extractor change.
CREATE FUNCTION ingestion.jorf_nominal_proof_is_removed(
    text_id text, article_ids text[], proof_edition_order timestamp without time zone
)
RETURNS boolean LANGUAGE sql STABLE PARALLEL SAFE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.jorf_removed_nominal_object AS removed
        JOIN ingestion.batch AS edition ON edition.id = removed.batch_id
        WHERE edition.source = 'jorf' AND edition.edition_order >= $3
          AND ((removed.object_kind IN ('text_structure', 'text_version') AND removed.object_id = $1)
               OR (removed.object_kind = 'article' AND removed.object_id = ANY ($2)))
    );
$$;

CREATE OR REPLACE VIEW ingestion.observation_visible_at_source AS
SELECT observation.*, batch.source AS batch_source, batch.publication_scope, batch.revision, batch.document_id
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.visibility = 'public'
  AND CASE WHEN batch.source = 'jorf' THEN NOT EXISTS (
    SELECT FROM (
        SELECT detail.text_id, detail.article_id, detail.published_on
        FROM ingestion.nominal_decision_observation AS detail
        WHERE detail.observation_id = observation.id
        UNION ALL
        SELECT detail.text_id, detail.article_id, detail.published_on
        FROM ingestion.person_observation AS person
        JOIN ingestion.nominal_decision_observation AS detail
          ON (detail.batch_id, detail.person_key) = (person.batch_id, person.source_entity_id)
        WHERE person.observation_id = observation.id
    ) AS act
    WHERE ingestion.jorf_nominal_proof_is_removed(
        act.text_id, ARRAY[act.article_id], coalesce(batch.edition_order, act.published_on::timestamp))
  ) ELSE true END
  AND NOT EXISTS (
    SELECT FROM ingestion.document AS edition
    WHERE batch.source = 'jorf' AND edition.id = batch.document_id
      AND ingestion.jorf_stock_observation_is_withdrawn(edition.version, edition.sha256, observation.observed_on)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = batch.document_id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (observation.external_id, observation.source_record_id)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = observation.id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_exclusion_group AS exclusion
    JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
        AND withdrawn.group_key = exclusion.group_key
    WHERE exclusion.observation_id = observation.id
      AND NOT (coalesce(exclusion.member_key, observation.external_id) = ANY (withdrawn.retained_keys))
  );

CREATE OR REPLACE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator,
       CASE WHEN batch.publication_scope = '' THEN subject.display_name
            ELSE btrim(concat_ws(' ', scoped_subject.given_name, scoped_subject.family_name)) END AS subject_name,
       batch.publication_scope
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN ingestion.batch AS batch ON batch.id = decision.batch_id
    AND (batch.source, batch.revision) = (projected.source, projected.revision)
LEFT JOIN read_model.projected_identity AS subject ON subject.entity_id = projected.subject_id
    AND batch.publication_scope = ''
LEFT JOIN ingestion.person_observation AS scoped_subject
    ON (scoped_subject.batch_id, scoped_subject.source_entity_id) = (decision.batch_id, decision.person_key)
    AND batch.publication_scope <> ''
-- Scoped decisions use the person observed in the same edition as the act.
WHERE CASE WHEN batch.publication_scope = '' THEN subject.entity_id IS NOT NULL ELSE
    read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
    AND EXISTS (SELECT FROM ingestion.public_observation_by_id(decision.observation_id))
    AND EXISTS (
        SELECT FROM knowledge.identity_evidence AS binding
        JOIN ingestion.public_observation_by_id(scoped_subject.observation_id) AS proof
            ON (proof.id, proof.batch_id) = (binding.observation_id, decision.batch_id)
        WHERE (binding.observation_id, binding.entity_id) = (scoped_subject.observation_id, projected.subject_id)
    )
END AND (projected.source <> 'jorf' OR NOT ingestion.jorf_nominal_proof_is_removed(
    decision.text_id, ARRAY[decision.article_id], coalesce(batch.edition_order, decision.published_on::timestamp)
)) AND NOT EXISTS (
    SELECT FROM ingestion.document AS edition
    WHERE projected.source = 'jorf' AND edition.id = projected.document_id
      AND ingestion.jorf_stock_observation_is_withdrawn(edition.version, edition.sha256, decision.published_on)
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal
    WHERE withdrawal.id IN (projected.document_id, subject.document_id)
) AND NOT EXISTS (
    SELECT FROM (VALUES
        (projected.source, 'document', projected.text_id),
        (projected.source, 'document', projected.article_id),
        (projected.source, 'observation', projected.external_id),
        (projected.source, 'observation', projected.source_record_id),
        (subject.source, 'observation', subject.external_id),
        (subject.source, 'observation', subject.source_record_id)
    ) AS key(source, scope, external_id)
    JOIN ingestion.withdrawal AS withdrawal USING (source, scope, external_id)
);

-- The common government proof also feeds the signature-date and government identity reads.
CREATE OR REPLACE VIEW read_model.government_nominal_decision_proof AS
SELECT decision.observation_id, decision.subject_id, decision.normalized_name, decision.text_id,
       decision.article_id, decision.document_id, decision.document_key, decision.source_record_id,
       decision.external_id, decision.source, decision.revision, decision.decision_kind, decision.title,
       decision.excerpt, decision.published_on, decision.signed_on, decision.effective_on,
       decision.context_locator, decision.context_excerpt, decision.locator, decision.subject_name,
       detail.government_act_silent
FROM read_model.nominal_decision AS decision
JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
WHERE decision.source = 'jorf' AND decision.decision_kind = 'nomination'
  AND (decision.effective_on IS NOT NULL OR NOT detail.government_act_silent OR
       NOT ingestion.jorf_nominal_proof_is_removed(
           detail.text_id, detail.government_act_article_ids, coalesce(batch.edition_order, detail.published_on::timestamp)))
  -- A newer scoped edition can revise another operative article of the same decree.
  AND NOT EXISTS (
    SELECT FROM knowledge.nominal_article_revision AS replacement
    JOIN ingestion.batch AS replacement_batch ON replacement_batch.id = replacement.batch_id
    WHERE replacement.source = 'jorf' AND replacement.text_id = decision.text_id
      AND (replacement.edition_order, replacement_batch.revision) > (batch.edition_order, batch.revision)
  );

-- Carry JORF document and stock-year withdrawals through reader version 26.
CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text, document_version text, digest text)
RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[document_key] || CASE document_source
        WHEN 'hatvp' THEN ARRAY['hatvp:' || digest || ':v2', 'hatvp:' || digest || ':v6',
                                'hatvp:' || digest || ':v7', 'hatvp:' || digest || ':v9']
        WHEN 'lobbying' THEN ARRAY['lobbying:' || digest]
        WHEN 'assemblee' THEN ARRAY['assemblee:' || digest,
                                   'assemblee:' || digest || ':mandates-v3',
                                   'assemblee:' || digest || ':mandates-v4',
                                   'assemblee:' || digest || ':mandates-v5']
        WHEN 'assemblee-archives' THEN ARRAY['assemblee-archives:' || digest || ':mandates-v1']
        WHEN 'senat' THEN ARRAY['senat:' || digest || ':mandates-v2']
        WHEN 'dila' THEN ARRAY['dila:' || digest || ':v2']
        WHEN 'assemblee-votes' THEN ARRAY['assemblee:' || digest]
        WHEN 'senat-votes' THEN ARRAY['senat:' || digest]
        WHEN 'assemblee-amendments' THEN ARRAY['assemblee-amendments:' || digest]
        WHEN 'senat-amendments' THEN ARRAY['senat-amendments:' || digest]
        WHEN 'decp' THEN ARRAY['decp:' || substring(document_version FROM
            '^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}):') || ':' || digest]
        WHEN 'entreprises' THEN ARRAY['entreprises:' || substring(document_key FROM
            '^annuaire:siren:([0-9]{9})$') || ':' || digest]
        WHEN 'recusals' THEN ARRAY['recusals:registre:' || digest]
        WHEN 'jorf' THEN ARRAY(SELECT 'jorf:' || digest || ':rules:' || version
                               FROM generate_series(7, 26) AS mapping(version) ORDER BY version)
        ELSE ARRAY[]::text[]
    END;
$$;

-- A historical "year" withdrawal targets articles from the same stock bytes in its stated years.
CREATE OR REPLACE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:(?:[1-9]|1[0-9]|2[0-6])$') AS match(parts)
        WHERE match.parts[1] = digest
          AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                                                  AND coalesce(match.parts[3], match.parts[2])::integer
    );
$$;
