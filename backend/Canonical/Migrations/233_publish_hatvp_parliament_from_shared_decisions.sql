-- Use the same lock order as the identity projector and earlier upgrades.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE VIEW knowledge.hatvp_parliament_active_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.state,
       proof.reference_id, proof.canonical_observation_id, proof.alias_observation_id,
       proof.declaration_observation_id, proof.xml_document_id
FROM knowledge.identity_candidate AS decision
CROSS JOIN LATERAL (
    SELECT event.id, event.current_state
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.method, event.rule_version, event.claim_observation_id, event.decision_observation_id) =
          (decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id)
    ORDER BY event.id DESC LIMIT 1
) AS latest
JOIN knowledge.hatvp_parliament_decision_evidence AS proof
    ON (proof.transition_id, proof.canonical_observation_id, proof.alias_observation_id) =
       (latest.id, decision.claim_observation_id, decision.decision_observation_id)
WHERE (decision.method, decision.rule_version) = ('exact_hatvp_parliament_declaration', 1)
  AND decision.state IN ('confirmed', 'ambiguous') AND latest.current_state = decision.state;

-- Scope a changed reference using the history of active candidates. A reference
-- may move to another declarant and need not be the candidate's primary reference.
CREATE VIEW knowledge.hatvp_parliament_active_reference_subjects AS
SELECT decision.reference_id, decision.subject_id AS alias_id
FROM knowledge.identity_candidate AS decision
WHERE (decision.method, decision.rule_version) = ('exact_hatvp_parliament_declaration', 1)
  AND decision.state <> 'superseded'
UNION
SELECT proof.reference_id, decision.subject_id
FROM knowledge.identity_candidate AS decision
JOIN knowledge.hatvp_parliament_decision_evidence AS proof
    ON (proof.canonical_observation_id, proof.alias_observation_id, proof.method, proof.rule_version) =
       (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version)
WHERE (decision.method, decision.rule_version) = ('exact_hatvp_parliament_declaration', 1)
  AND decision.state <> 'superseded';

CREATE OR REPLACE FUNCTION knowledge.hatvp_parliament_reference_subjects(reference_ids text[])
RETURNS SETOF uuid LANGUAGE sql STABLE STRICT AS $$
    WITH touched_tuples AS MATERIALIZED (
        SELECT DISTINCT xml.declaration_id, xml.declaration_version
        FROM ingestion.hatvp_parliament_xml_proof AS xml WHERE xml.reference_id = ANY(reference_ids)
    ), related_references AS MATERIALIZED (
        SELECT DISTINCT xml.reference_id FROM touched_tuples
        JOIN ingestion.hatvp_parliament_xml_proof AS xml USING (declaration_id, declaration_version)
    )
    SELECT mapped.person_id
    FROM ingestion.current_hatvp_parliament_export AS export
    JOIN ingestion.declaration_observation AS filing ON filing.batch_id = export.batch_id
    JOIN touched_tuples AS tuple ON (tuple.declaration_id, tuple.declaration_version) =
                                  (filing.provider_id, filing.provider_version)
    JOIN knowledge.declaration AS mapped ON mapped.observation_id = filing.observation_id
    UNION
    SELECT history.alias_id FROM knowledge.hatvp_parliament_active_reference_subjects AS history
    WHERE history.reference_id = ANY(reference_ids)
       OR history.reference_id IN (SELECT reference_id FROM related_references);
$$;

CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_link_evidence AS
SELECT published.canonical_id, published.alias_id, xml.actor_key,
       published.canonical_observation_id, actor.locator AS canonical_locator,
       actor_document.id AS canonical_document_id, actor_document.sha256 AS canonical_sha256, actor_document.url AS canonical_url,
       published.alias_observation_id, person.locator AS alias_locator,
       published.declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export_document.id AS export_document_id, export_document.sha256 AS export_sha256, export_document.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM knowledge.hatvp_parliament_active_decision_evidence AS published
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.active_hatvp_parliament_xml_proof
    WHERE (id, xml_document_id) = (published.reference_id, published.xml_document_id)
      AND valid_until > transaction_timestamp() LIMIT 1
) AS xml
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = published.declaration_observation_id
    AND (declaration.provider_id, declaration.provider_version) = (xml.declaration_id, xml.declaration_version)
JOIN ingestion.batch AS export ON export.id = declaration.batch_id AND export.source = 'hatvp' AND export.publication_scope = ''
JOIN ingestion.source AS active_export ON (active_export.key, active_export.revision) = (export.source, export.revision)
JOIN knowledge.source_projection AS projected_export ON (projected_export.source, projected_export.revision) = (export.source, export.revision)
JOIN ingestion.document AS export_document ON export_document.id = export.document_id
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = published.declaration_observation_id LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = published.alias_observation_id AND batch_id = export.id LIMIT 1
) AS person
CROSS JOIN LATERAL (
    SELECT locator, batch_id FROM ingestion.public_observation WHERE id = published.canonical_observation_id LIMIT 1
) AS actor
JOIN ingestion.batch AS actor_batch ON actor_batch.id = actor.batch_id
JOIN ingestion.source AS active_actor ON (active_actor.key, active_actor.revision) = (actor_batch.source, actor_batch.revision)
JOIN knowledge.source_projection AS projected_actor ON (projected_actor.source, projected_actor.revision) = (actor_batch.source, actor_batch.revision)
JOIN ingestion.document AS actor_document ON actor_document.id = actor_batch.document_id
WHERE published.state = 'confirmed' AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ANY(CASE actor_batch.source WHEN 'senat' THEN ARRAY['senat', 'senat-votes']
          ELSE ARRAY['assemblee', 'assemblee-archives', 'assemblee-votes'] END)
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (xml.actor_key, split_part(xml.actor_key, ':', 3), 'canonical:person:' || xml.actor_key)
) AND NOT EXISTS (
    SELECT FROM (
        SELECT 1 FROM ingestion.active_hatvp_parliament_xml_proof AS competing
        WHERE (competing.declaration_id, competing.declaration_version) = (xml.declaration_id, xml.declaration_version)
          AND (competing.actor_key, competing.dossier_url) <> (xml.actor_key, xml.dossier_url)
        LIMIT 1
    ) AS conflict
) AND (actor_batch.source <> 'assemblee-archives' OR NOT EXISTS (
    SELECT FROM ingestion.source AS accepted WHERE accepted.key = 'assemblee' AND accepted.revision > 0
      AND NOT EXISTS (SELECT FROM knowledge.source_projection AS projection
          WHERE (projection.source, projection.revision) = (accepted.key, accepted.revision))
));

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.state = 'confirmed'
UNION ALL
SELECT proof.canonical_id, proof.hatvp_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT proof.canonical_id, proof.jorf_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

UPDATE knowledge.identity_publication_proof_adapter
SET direct_rule_version = 1
WHERE method = 'exact_hatvp_parliament_declaration';

-- The previous worker can finish its writes during a rolling upgrade.
DROP TRIGGER refresh_identity_publication_insert ON knowledge.hatvp_parliament_identity_link;
DROP TRIGGER refresh_identity_publication_update ON knowledge.hatvp_parliament_identity_link;
DROP TRIGGER refresh_identity_publication_delete ON knowledge.hatvp_parliament_identity_link;

SELECT knowledge.refresh_identity_publication(ARRAY(
    SELECT decision.subject_id FROM knowledge.identity_candidate AS decision
    WHERE (decision.method, decision.rule_version, decision.state) = ('exact_hatvp_parliament_declaration', 1, 'confirmed')
    UNION
    SELECT alias_id FROM knowledge.identity_publication_link WHERE method = 'exact_hatvp_parliament_declaration'
));

-- Reconcile historical evidence against the current catalogue after upgrading.
INSERT INTO knowledge.hatvp_parliament_recheck (reference_id) VALUES (NULL) ON CONFLICT DO NOTHING;
