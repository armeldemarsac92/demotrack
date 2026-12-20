-- An accepted directory can outlive its current projection. Its event may
-- still be waiting for delivery when the migration runs.
INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
SELECT b.id, b.document_id, '[]'::jsonb
FROM ingestion.batch b
JOIN ingestion.document doc ON doc.id = b.document_id
WHERE b.publication_scope = '' AND b.publication_mode = 'snapshot' AND b.contract_version = 1
  AND doc.analysis_input IS NULL
  AND (EXISTS (SELECT FROM knowledge.snapshot_publication p WHERE p.batch_id = b.id)
       OR EXISTS (SELECT FROM events.event_journal j
                  WHERE (j.import_id, j.source, j.revision) = (b.id, b.source, b.revision)))
  AND EXISTS (SELECT FROM ingestion.official_hearing_affiliation_input i WHERE i.batch_id = b.id AND i.reference)
ON CONFLICT DO NOTHING;

-- One stable identity calculation for immediate and delayed projections.
CREATE FUNCTION knowledge.source_identity_uuid(authority text, category text, identifier text)
RETURNS uuid LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT overlay(overlay(left(encode(sha256(convert_to(jsonb_build_array(
        'demotrack.identity.v1', authority, category, identifier
    )::text, 'UTF8')), 'hex'), 32) placing '8' from 13) placing '8' from 17)::uuid
$$;

CREATE VIEW ingestion.directory_reference_correction AS
SELECT b.source, change->>'ObsoleteKey' AS obsolete_key
FROM ingestion.position_snapshot edition
JOIN ingestion.batch b ON b.id = edition.batch_id
CROSS JOIN LATERAL jsonb_array_elements(edition.corrections) change
WHERE b.publication_scope = '' AND edition.corrections <> '[]'::jsonb;

-- A directory key reused for different people cannot identify either
-- holder unambiguously. Keep the dependency even after a withdrawal so a
-- previously blocked attribution can be reconsidered.
CREATE VIEW ingestion.directory_holder_conflict AS
SELECT holder.observation_id AS holder_id, holder.normalized_name AS name, other.observation_id AS conflicting_id
FROM ingestion.position_snapshot edition
JOIN ingestion.batch b ON b.id = edition.batch_id
JOIN ingestion.person_observation holder ON holder.batch_id = b.id
JOIN ingestion.batch rival ON rival.source = b.source AND rival.id <> b.id
JOIN ingestion.person_observation other ON (other.batch_id, other.source_entity_id) =
    (rival.id, holder.source_entity_id)
WHERE b.publication_scope = '' AND rival.publication_scope = '' AND rival.publication_mode = 'snapshot'
  AND holder.normalized_name <> other.normalized_name;

CREATE VIEW ingestion.ambiguous_directory_holder AS
SELECT conflict.holder_id
FROM ingestion.directory_holder_conflict conflict
JOIN ingestion.public_observation other ON other.id = conflict.conflicting_id
WHERE other.assertion_kind = 'official_record';

-- Keep the three original observations together. The catalogue of current
-- positions, the employment period and the rest of the roster are unchanged.
CREATE VIEW ingestion.past_directory_reference AS
SELECT input.*, holder.source_entity_id, doc.id AS document_id, doc.producer, doc.sha256, doc.url,
       role.observed_on AS attested_on
FROM ingestion.official_hearing_affiliation_input input
JOIN ingestion.position_snapshot edition ON edition.batch_id = input.batch_id
JOIN ingestion.batch b ON b.id = edition.batch_id AND b.document_id = edition.input_document_id
JOIN knowledge.source_projection current ON current.source = input.source AND current.revision > input.revision
JOIN ingestion.person_observation holder ON holder.observation_id = input.holder_id
JOIN ingestion.observation role ON role.id = input.observation_id
JOIN ingestion.document doc ON doc.id = b.document_id AND doc.source = b.source
WHERE input.reference AND input.publication_scope = '' AND b.publication_mode = 'snapshot'
  AND doc.analysis_input IS NULL AND doc.producer <> '' AND doc.url <> '' AND role.observed_on IS NOT NULL
  AND strpos(input.name, ' ') > 0 AND input.given_name ~ '[[:alpha:]]{2}' AND input.family_name ~ '[[:alpha:]]{2}'
  AND input.institution <> '' AND input.title <> ''
  AND NOT EXISTS (
      SELECT FROM unnest(ARRAY[input.observation_id,input.holder_id,input.employer_id]) piece(id)
      WHERE NOT EXISTS (SELECT FROM ingestion.public_observation public
                        WHERE public.id = piece.id AND public.assertion_kind = 'official_record')
         OR EXISTS (SELECT FROM ingestion.observation_document linked
                    WHERE linked.observation_id = piece.id AND linked.document_id <> doc.id))
  AND NOT EXISTS (SELECT FROM ingestion.directory_reference_correction correction
                  WHERE (correction.source, correction.obsolete_key) = (input.source, role.external_id))
  AND NOT EXISTS (SELECT FROM ingestion.ambiguous_directory_holder other WHERE other.holder_id = input.holder_id);

-- A correction applies to the designated key even if the earlier edition
-- reappears. Both current and historical support use the same decision reader.
DO $$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.official_hearing_affiliation_proof AS
        SELECT live.* FROM (%s) live
        WHERE NOT live.reference OR (NOT EXISTS (
            SELECT FROM ingestion.ambiguous_directory_holder other WHERE other.holder_id = live.holder_id)
        AND NOT EXISTS (
            SELECT FROM ingestion.directory_reference_correction correction
            JOIN ingestion.observation role ON role.id = live.observation_id
            WHERE (correction.source, correction.obsolete_key) = (live.source, role.external_id)))
        UNION ALL
        SELECT prior.observation_id, prior.holder_id, prior.employer_id, prior.name, prior.institution, prior.title,
               prior.reference, prior.source, jsonb_build_array(prior.source, prior.publication_scope)::text,
               actor.entity_id, prior.document_id, prior.producer, prior.sha256, prior.url,
               NULL::bigint, prior.attested_on, NULL::bigint
        FROM ingestion.past_directory_reference prior
        JOIN knowledge.identity_evidence actor ON actor.observation_id = prior.holder_id
    $view$, rtrim(pg_get_viewdef('knowledge.official_hearing_affiliation_proof'::regclass), E'; \n'));
END;
$$;

-- Re-evaluate old decisions and late candidates at startup through the regular worker.
INSERT INTO knowledge.official_hearing_affiliation_recheck(name)
SELECT DISTINCT mention.name FROM ingestion.official_hearing_affiliation_input mention
WHERE NOT mention.reference AND EXISTS (
    SELECT FROM ingestion.past_directory_reference prior WHERE prior.name = mention.name)
ON CONFLICT DO NOTHING;

-- An exact participant of a corroborated proof need no longer appear in the
-- current directory. These fields are read only for a validated link.
CREATE VIEW read_model.directory_actor AS
SELECT actor.entity_id, 'person'::text AS kind, concat_ws(' ', person.given_name, person.family_name) AS display_name,
       person.normalized_name, actor.observation_id, b.source, person.source_entity_id, b.revision, b.document_id
FROM knowledge.identity_evidence actor
JOIN ingestion.person_observation person ON person.observation_id = actor.observation_id
JOIN ingestion.batch b ON b.id = person.batch_id;

-- Detail lookup only. This does not turn an omitted holder into a member of
-- the latest roster, a search result for a current office or a new candidate.
CREATE FUNCTION read_model.detailed_identity(requested uuid)
RETURNS SETOF read_model.directory_actor LANGUAGE plpgsql STABLE STRICT ROWS 1
SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
        SELECT i.entity_id, i.kind, i.display_name, i.normalized_name, i.observation_id, i.source,
               i.source_entity_id, i.revision, i.document_id
        FROM read_model.published_identity i WHERE i.entity_id = requested;
    IF FOUND THEN RETURN; END IF;
    RETURN QUERY
        SELECT actor.*
        FROM knowledge.identity_candidate d
        CROSS JOIN LATERAL read_model.official_affiliations_for_pair(d.claimant_id, d.subject_id) link
        JOIN read_model.directory_actor actor ON actor.observation_id = link.canonical_observation_id
        WHERE (d.claimant_id, d.method, d.rule_version, d.state) =
            (requested, 'official_position_affiliation', 1, 'confirmed')
          AND (link.claim_observation_id, link.decision_observation_id) = (d.claim_observation_id, d.decision_observation_id)
        ORDER BY actor.revision DESC, actor.observation_id LIMIT 1;
END;
$$;
