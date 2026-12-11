ALTER TABLE ingestion.hatvp_parliament_reference
    ADD COLUMN checked_export_batch_id uuid REFERENCES ingestion.batch (id),
    ADD COLUMN checked_export_matched boolean NOT NULL DEFAULT false;

WITH historical_parent AS (
    SELECT reference.id, reference.xml_document_id, batch.id AS batch_id
    FROM ingestion.hatvp_parliament_reference AS reference
    CROSS JOIN LATERAL (
        SELECT batch.id FROM ingestion.batch AS batch
        JOIN ingestion.document AS export ON export.id = batch.document_id
        WHERE batch.source = 'hatvp' AND batch.publication_scope = ''
          AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
          AND batch.accepted_at <= reference.checked_at
        ORDER BY batch.revision DESC LIMIT 1
    ) AS batch
    WHERE reference.checked_at IS NOT NULL
)
UPDATE ingestion.hatvp_parliament_reference AS reference SET
    checked_export_batch_id = historical_parent.batch_id,
    checked_export_matched = EXISTS (
        SELECT FROM ingestion.hatvp_parliament_xml_proof AS proof
        JOIN ingestion.declaration_observation AS filing ON (filing.batch_id, filing.provider_id, filing.provider_version)
            = (historical_parent.batch_id, proof.declaration_id, proof.declaration_version)
        WHERE (proof.reference_id, proof.document_id) = (historical_parent.id, historical_parent.xml_document_id)
    )
FROM historical_parent WHERE reference.id = historical_parent.id;

CREATE VIEW ingestion.current_hatvp_parliament_export AS
SELECT batch.id AS batch_id, export.id AS document_id, export.sha256, export.url
FROM ingestion.source AS active
JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (active.key, active.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    AND batch.publication_scope = ''
JOIN ingestion.document AS export ON export.id = batch.document_id
    AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
WHERE active.key = 'hatvp' AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = active.key AND withdrawal.scope = 'document'
        AND withdrawal.external_id = export.external_id
);

CREATE INDEX hatvp_parliament_reference_dossier_idx
    ON ingestion.hatvp_parliament_reference (last_index_id, dossier_url, actor_key);

CREATE OR REPLACE VIEW ingestion.active_hatvp_parliament_reference AS
SELECT reference.id, reference.actor_key, reference.dossier_url, reference.xml_filename, reference.last_index_id,
       reference.active_since, reference.check_revision, reference.checked_at, reference.next_check_at, reference.outcome,
       reference.xml_document_id, reference.proved_at, reference.valid_until,
       entry.locator AS index_locator, catalogue.observed_at AS index_observed_at,
       index_document.external_id AS index_document_key, index_document.sha256 AS index_sha256,
       index_document.url AS index_url, reference.checked_export_batch_id, reference.checked_export_matched
FROM ingestion.hatvp_parliament_index AS catalogue
JOIN ingestion.document AS index_document ON index_document.id = catalogue.document_id
JOIN ingestion.hatvp_parliament_index_entry AS entry ON entry.index_id = catalogue.document_id
JOIN ingestion.hatvp_parliament_reference AS reference ON reference.id = entry.reference_id
    AND reference.last_index_id = entry.index_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source IN ('hatvp-parliament-proofs', 'hatvp')
      AND ((withdrawal.scope = 'document' AND withdrawal.external_id = index_document.external_id)
        OR (withdrawal.scope = 'observation' AND withdrawal.external_id IN (
            reference.id, reference.actor_key, 'canonical:person:' || reference.actor_key)))
) AND NOT EXISTS (
    SELECT FROM ingestion.hatvp_parliament_reference AS competing
    JOIN ingestion.hatvp_parliament_index_entry AS membership ON (membership.index_id, membership.reference_id)
        = (competing.last_index_id, competing.id)
    WHERE (competing.last_index_id, competing.dossier_url) = (reference.last_index_id, reference.dossier_url)
      AND competing.actor_key <> reference.actor_key
);

CREATE FUNCTION knowledge.hatvp_parliament_filing_name_matches(official_name text, filing_name text)
RETURNS boolean LANGUAGE plpgsql IMMUTABLE STRICT AS $$
DECLARE
    official text := normalize(lower(regexp_replace(official_name, '^[[:space:]]+|[[:space:]]+$', '', 'g')), NFD);
    filing text := normalize(lower(regexp_replace(filing_name, '^[[:space:]]+|[[:space:]]+$', '', 'g')), NFD);
    filing_position integer := 1;
    letter text;
BEGIN
    IF filing = '' THEN
        RETURN false;
    END IF;

    FOR character_index IN 1..length(official) LOOP
        letter := substring(official, character_index, 1);
        IF letter = substring(filing, filing_position, 1) THEN
            filing_position := filing_position + 1;
        ELSIF ascii(letter) NOT BETWEEN 768 AND 879 THEN
            -- U+0300–U+036F are the Unicode Combining Diacritical Marks used by decomposed Latin accents.
            RETURN false;
        END IF;
    END LOOP;

    RETURN filing_position = length(filing) + 1;
END;
$$;

CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_candidate AS
SELECT actor.entity_id AS canonical_id, declarant.entity_id AS alias_id, actor.actor_key,
       actor.observation_id AS canonical_observation_id, actor.locator AS canonical_locator,
       actor.document_id AS canonical_document_id, actor.sha256 AS canonical_sha256, actor.url AS canonical_url,
       declarant.observation_id AS alias_observation_id, person.locator AS alias_locator,
       filing.id AS declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export.id AS export_document_id, export.sha256 AS export_sha256, export.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM ingestion.active_hatvp_parliament_xml_proof AS xml
JOIN ingestion.source AS active ON active.key = 'hatvp'
JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (active.key, active.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    AND batch.publication_scope = ''
JOIN ingestion.document AS export ON export.id = batch.document_id
    AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
JOIN ingestion.declaration_observation AS declaration ON (declaration.batch_id, declaration.provider_id, declaration.provider_version)
    = (batch.id, xml.declaration_id, xml.declaration_version) AND declaration.declaration_kind IN ('DI', 'DIA')
JOIN knowledge.declaration AS mapped ON mapped.observation_id = declaration.observation_id
JOIN read_model.projected_identity AS declarant ON declarant.entity_id = mapped.person_id AND declarant.kind = 'person'
    AND (declarant.source, declarant.revision, declarant.document_id) = (batch.source, batch.revision, batch.document_id)
    AND declarant.source_entity_id = declaration.person_key AND starts_with(declarant.source_entity_id, 'hatvp:person:')
CROSS JOIN LATERAL (
    SELECT id, locator, external_id FROM ingestion.public_observation
    WHERE id = declaration.observation_id AND assertion_kind = 'declaration'
      AND starts_with(external_id, 'hatvp:declaration:') LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = declarant.observation_id AND batch_id = batch.id AND assertion_kind = 'declaration'
      AND source_record_id = filing.external_id AND locator = filing.locator || '/general/declarant' LIMIT 1
) AS person
JOIN read_model.hatvp_parliament_actor_proof AS actor ON actor.actor_key = xml.actor_key
WHERE xml.valid_until > statement_timestamp()
  -- Name agreement only vetoes a contradictory documentary chain.
  AND knowledge.hatvp_parliament_filing_name_matches(actor.display_name, declarant.display_name)
  AND (actor.source <> 'assemblee-archives' OR (
      NOT EXISTS (
          SELECT FROM read_model.hatvp_parliament_actor_proof AS current_actor
          WHERE current_actor.actor_key = actor.actor_key AND current_actor.source = 'assemblee'
      ) AND NOT EXISTS (
          SELECT FROM ingestion.source AS accepted WHERE accepted.key = 'assemblee' AND accepted.revision > 0
            AND NOT EXISTS (SELECT FROM knowledge.source_projection AS published
                WHERE (published.source, published.revision) = (accepted.key, accepted.revision))
      )
  ))
  AND NOT EXISTS (
      SELECT FROM ingestion.active_hatvp_parliament_xml_proof AS competing
      WHERE (competing.declaration_id, competing.declaration_version) = (xml.declaration_id, xml.declaration_version)
        AND (competing.actor_key, competing.dossier_url) <> (xml.actor_key, xml.dossier_url)
  );

SELECT knowledge.refresh_hatvp_parliament_identity_links();
