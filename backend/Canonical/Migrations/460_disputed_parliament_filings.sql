-- A reference can dispute a dossier before its XML has been fetched.
-- Keep all live XML claims until every owner of each claimed dossier is known.
CREATE VIEW ingestion.hatvp_filing_dossier AS
SELECT xml.declaration_id, xml.declaration_version,
       CASE WHEN count(DISTINCT (r.actor_key, r.dossier_url)) = 1 THEN min(xml.dossier_url) END AS dossier_url
FROM ingestion.permitted_hatvp_xml AS xml
CROSS JOIN LATERAL (
    SELECT actor_key, dossier_url FROM ingestion.permitted_hatvp_reference
    WHERE dossier_url = xml.dossier_url OFFSET 0
) AS r
GROUP BY xml.declaration_id, xml.declaration_version;

CREATE OR REPLACE VIEW ingestion.active_hatvp_parliament_xml_proof AS
SELECT xml.* FROM ingestion.permitted_hatvp_xml AS xml
JOIN ingestion.hatvp_filing_dossier USING (declaration_id, declaration_version, dossier_url);

CREATE OR REPLACE FUNCTION read_model.declaration_url(provider_id text, provider_version text)
RETURNS text LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT dossier_url FROM ingestion.hatvp_filing_dossier
    WHERE (declaration_id, declaration_version) = (provider_id, provider_version);
$$;

CREATE OR REPLACE VIEW read_model.disputed_filing AS
SELECT DISTINCT mapped.person_id AS entity_id
FROM ingestion.hatvp_filing_dossier AS dossier
CROSS JOIN ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.declaration_observation AS filing ON (filing.batch_id, filing.provider_id, filing.provider_version) =
    (export.batch_id, dossier.declaration_id, dossier.declaration_version)
JOIN knowledge.declaration AS mapped ON mapped.observation_id = filing.observation_id
WHERE dossier.dossier_url IS NULL
  AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = filing.observation_id OFFSET 0);

-- No second arbitration over an already filtered subset.
CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_candidate AS
SELECT actor.entity_id AS canonical_id, author.entity_id AS alias_id, actor.actor_key,
       actor.observation_id AS canonical_observation_id, actor.locator AS canonical_locator,
       actor.document_id AS canonical_document_id, actor.sha256 AS canonical_sha256, actor.url AS canonical_url,
       author.observation_id AS alias_observation_id, person.locator AS alias_locator,
       filing.id AS declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export.document_id AS export_document_id, export.sha256 AS export_sha256, export.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM ingestion.active_hatvp_parliament_xml_proof AS xml
CROSS JOIN ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.declaration_observation AS entry ON (entry.batch_id, entry.provider_id, entry.provider_version) =
    (export.batch_id, xml.declaration_id, xml.declaration_version) AND entry.declaration_kind IN ('DI','DIA')
JOIN knowledge.declaration AS mapped ON mapped.observation_id = entry.observation_id
JOIN read_model.projected_identity AS author ON author.entity_id = mapped.person_id
    AND author.source_entity_id = entry.person_key AND author.source = 'hatvp' AND author.kind = 'person'
    AND author.document_id = export.document_id AND starts_with(author.source_entity_id, 'hatvp:person:')
CROSS JOIN LATERAL (
    SELECT id, locator, external_id FROM ingestion.public_observation
    WHERE id = entry.observation_id AND assertion_kind = 'declaration'
      AND starts_with(external_id, 'hatvp:declaration:') LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = author.observation_id AND batch_id = export.batch_id AND assertion_kind = 'declaration'
      AND source_record_id = filing.external_id AND locator = filing.locator || '/general/declarant' LIMIT 1
) AS person
CROSS JOIN LATERAL (
    SELECT * FROM read_model.hatvp_parliament_actor_proof WHERE actor_key = xml.actor_key
    ORDER BY source = 'assemblee-archives' LIMIT 1
) AS actor
WHERE knowledge.hatvp_parliament_filing_name_matches(actor.display_name, author.display_name)
  AND (actor.profile_url IS NULL OR actor.profile_url = xml.dossier_url)
  AND (actor.source <> 'assemblee-archives' OR (
      NOT EXISTS (SELECT FROM ingestion.batch AS next
                      WHERE next.source = 'assemblee' AND next.publication_scope = ''
                        AND next.revision > coalesce((SELECT revision FROM knowledge.source_projection WHERE source = 'assemblee'), 0))))
  AND EXISTS (
      SELECT FROM (
          SELECT observation_id, organization_id, document_id FROM read_model.projected_position
          WHERE person_id = actor.entity_id OFFSET 0
      ) AS held
      JOIN ingestion.position_observation AS term USING (observation_id)
      JOIN read_model.projected_identity AS chamber ON chamber.entity_id = held.organization_id
      JOIN ingestion.organization_observation AS body ON body.observation_id = chamber.observation_id
      WHERE held.document_id = actor.document_id
        AND term.position_kind = 'parliamentary_mandate' AND body.organization_kind = 'parliamentary_chamber'
        AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = held.observation_id OFFSET 0)
        AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = chamber.observation_id OFFSET 0)
      OFFSET 0);

SELECT knowledge.recheck_provider_links()
WHERE EXISTS (
    SELECT FROM read_model.disputed_filing d
    JOIN knowledge.identity_candidate c ON c.subject_id = d.entity_id
    WHERE c.method = 'exact_hatvp_parliament_declaration' AND c.state = 'confirmed'
);
