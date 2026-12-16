-- Reuse the edition mode. Only restored installations support historical article stocks.
ALTER TABLE ingestion.batch DROP CONSTRAINT batch_publication_mode_check;
DO $modes$
BEGIN
    IF EXISTS (SELECT FROM pg_attribute WHERE attrelid = 'ingestion.batch'::regclass
               AND attname = 'jorf_stock_article_base_id' AND NOT attisdropped) THEN
        ALTER TABLE ingestion.batch ADD CONSTRAINT batch_publication_mode_check
            CHECK (publication_mode IN ('snapshot', 'incremental', 'stock_articles', 'private_facts', 'restriction'));
    ELSE
        ALTER TABLE ingestion.batch ADD CONSTRAINT batch_publication_mode_check
            CHECK (publication_mode IN ('snapshot', 'incremental', 'private_facts', 'restriction'));
    END IF;
END
$modes$;

ALTER TABLE ingestion.batch ADD CONSTRAINT private_review_scope
    CHECK (publication_mode NOT IN ('private_facts', 'restriction') OR publication_scope <> '');

-- Earlier RNE captures are private. Their source revisions, evidence and delivery receipts do not change.
UPDATE ingestion.batch AS batch
SET publication_mode = CASE WHEN EXISTS (
        SELECT FROM ingestion.observation WHERE batch_id = batch.id
    ) THEN 'private_facts' ELSE 'restriction' END
WHERE source = 'inpi' AND publication_mode = 'snapshot' AND publication_scope <> '';

CREATE INDEX restricted_observations_by_batch ON ingestion.observation (batch_id) WHERE visibility = 'restricted';

-- Review is confined to the accepted and projected revision. Each type of evidence still needs its own rights.
DO $review$
DECLARE
    provider text := 'NULL::bigint';
    legacy_rights text := 'false';
BEGIN
    IF to_regclass('ingestion.wikidata_claim_observation') IS NOT NULL THEN
        provider := 'batch.provider_revision';
        legacy_rights := $other$
            batch.source = 'cada' OR batch.source = 'wikidata' AND EXISTS (
                SELECT FROM ingestion.wikidata_claim_observation AS claim
                WHERE claim.observation_id = observation.id AND
                    ingestion.wikidata_biography_is_public('biographies:person:' || claim.biography_id, claim.biography_url)
            )
        $other$;
    END IF;

    EXECUTE format($view$
    CREATE OR REPLACE VIEW ingestion.current_documentary_review AS
    SELECT observation.id, batch.source, batch.publication_scope, batch.revision, observation.kind,
           observation.external_id, observation.source_record_id, observation.locator,
           observation.assertion_kind, observation.observed_on, %s AS provider_revision,
           document.external_id AS document_key, document.title AS document, document.producer,
           document.url, document.license,
           CASE WHEN batch.publication_mode = 'private_facts' THEN split_part(document.version, ':capture:', 1) ELSE document.version END AS version,
           document.sha256, document.collected_at, document.published_on
    FROM ingestion.source_scope AS accepted
    JOIN knowledge.scope_projection AS projected USING (source, scope, revision)
    JOIN ingestion.batch AS batch
        ON (batch.source, batch.publication_scope, batch.revision) = (accepted.source, accepted.scope, accepted.revision)
    JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.visibility = 'restricted'
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawn WHERE withdrawn.source = batch.source
            AND ((withdrawn.scope = 'document' AND withdrawn.external_id IN (document.external_id, document.url, accepted.scope))
              OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (observation.external_id, observation.source_record_id)))
      ) AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key AS alias
          JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
              (batch.source, alias.scope, alias.external_id)
          WHERE alias.observation_id = observation.id
      ) AND (
          (batch.publication_mode = 'private_facts' AND batch.source = 'inpi'
              AND ingestion.rne_scope_is_eligible(batch.publication_scope)
              AND NOT ingestion.rne_document_is_withdrawn(batch.publication_scope, document.external_id, document.url,
                  document.sha256, document.provider_updated_at)
              AND (observation.kind = 'registry_unit' OR EXISTS (
                  SELECT FROM ingestion.registry_mandate_observation AS mandate
                  WHERE mandate.observation_id = observation.id AND ingestion.rne_holder_is_eligible(mandate.holder_siren)
              )))
          OR (batch.publication_mode IN ('snapshot', 'incremental') AND (%s))
      )
    $view$, provider, legacy_rights);
END
$review$;

-- Rebuild contracted and private captures without granting publication rights.
CREATE OR REPLACE VIEW knowledge.maintained_batch AS
SELECT batch.id, current.source, current.scope, current.revision
FROM knowledge.published_revision AS current
JOIN ingestion.batch AS batch USING (source, revision)
WHERE current.visible OR EXISTS (
    SELECT FROM ingestion.legal_unit_observation AS unit WHERE unit.batch_id = batch.id)
    OR ((batch.publication_mode IN ('private_facts', 'restriction') OR EXISTS (
            SELECT FROM ingestion.batch_coverage WHERE batch_id = batch.id AND kind = 'contract_occurrence'))
        AND EXISTS (
            SELECT FROM ingestion.source_scope AS accepted
            WHERE (accepted.source, accepted.scope, accepted.revision)
                = (current.source, current.scope, current.revision)));
