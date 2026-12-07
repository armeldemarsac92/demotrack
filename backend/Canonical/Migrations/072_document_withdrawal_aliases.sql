-- The former graph keyed these documents by edition. Keep the keys bound to the exact
-- bytes (and, where applicable, the resource or mapping) rather than the canonical filename.
CREATE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text, document_version text, digest text)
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
        WHEN 'jorf' THEN ARRAY['jorf:' || digest || ':rules:7', 'jorf:' || digest || ':rules:8']
        ELSE ARRAY[]::text[]
    END;
$$;

-- Resolve the registered keys against already imported and future document editions.
CREATE VIEW ingestion.withdrawn_document AS
SELECT document.id, document.source, withdrawal.external_id AS withdrawal_key
FROM ingestion.document AS document
JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = document.source AND withdrawal.scope = 'document'
    AND withdrawal.external_id = ANY (ingestion.document_withdrawal_keys(
        document.source, document.external_id, document.version, document.sha256));

CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT observation.*
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.visibility = 'public'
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

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);

CREATE OR REPLACE VIEW read_model.relationship AS
SELECT projected.observation_id, projected.subject_id, projected.object_id,
       detail.relationship_type, observation.observed_on,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references
FROM read_model.projected_relationship AS projected
JOIN ingestion.relationship_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS subject ON subject.entity_id = projected.subject_id
JOIN read_model.identity AS object ON object.entity_id = projected.object_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
);

CREATE OR REPLACE VIEW ingestion.current_hatvp_parliament_export AS
SELECT batch.id AS batch_id, export.id AS document_id, export.sha256, export.url
FROM ingestion.source AS active
JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (active.key, active.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    AND batch.publication_scope = ''
JOIN ingestion.document AS export ON export.id = batch.document_id
    AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
WHERE active.key = 'hatvp' AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = export.id
);

CREATE OR REPLACE FUNCTION ingestion.parliament_actor_withdrawn(vote_source text, actor_key text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    actor_sources text[];
    actor_prefix text;
    key_pattern text;
    raw_key text;
BEGIN
    CASE
        WHEN vote_source IN ('assemblee-votes', 'assemblee-amendments') THEN
            actor_sources := ARRAY['assemblee', 'assemblee-archives'];
            actor_prefix := 'assemblee:person:';
            key_pattern := '^PA[0-9]+$';
        WHEN vote_source IN ('senat-votes', 'senat-amendments') THEN
            actor_sources := ARRAY['senat'];
            actor_prefix := 'senat:person:';
            key_pattern := '^[A-Za-z0-9]{6}$';
        ELSE RETURN false;
    END CASE;

    raw_key := substr(actor_key, length(actor_prefix) + 1);
    IF NOT starts_with(actor_key, actor_prefix) OR raw_key !~ key_pattern THEN
        RETURN false;
    END IF;

    IF EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = ANY(array_append(actor_sources, vote_source))
          AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (actor_key, raw_key)
          AND (withdrawal.external_id = actor_key OR vote_source IN ('assemblee-votes', 'assemblee-amendments') OR EXISTS (
              SELECT FROM ingestion.batch AS batch
              JOIN ingestion.person_observation AS person ON person.batch_id = batch.id AND person.source_entity_id = actor_key
              JOIN ingestion.observation AS observation ON observation.id = person.observation_id
              WHERE batch.source = ANY(actor_sources)
                AND observation.visibility = 'public' AND observation.assertion_kind = 'official_record'
          ))
    ) THEN
        RETURN true;
    END IF;

    -- Read person proofs only if an actor source has withdrawn a document.
    IF NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = ANY(actor_sources) AND withdrawal.scope = 'document'
    ) THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT
        FROM ingestion.batch AS batch
        JOIN ingestion.person_observation AS person ON person.batch_id = batch.id AND person.source_entity_id = actor_key
        JOIN ingestion.observation AS observation ON observation.id = person.observation_id
        JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = batch.document_id
        WHERE batch.source = ANY(actor_sources)
          AND observation.visibility = 'public' AND observation.assertion_kind = 'official_record'
    ) AND NOT EXISTS (
        SELECT
        FROM knowledge.identity AS registered
        CROSS JOIN LATERAL (
            SELECT 1 FROM read_model.identity AS published WHERE published.entity_id = registered.id LIMIT 1
        ) AS visible
        WHERE registered.source = ANY(actor_sources) AND registered.kind = 'person' AND registered.source_entity_id = actor_key
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator, subject.display_name AS subject_name
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.projected_identity AS subject ON subject.entity_id = projected.subject_id
WHERE NOT EXISTS (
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

CREATE OR REPLACE VIEW read_model.nominal_identity_link AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, candidate.reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
JOIN read_model.projected_nominal_decision AS decision ON decision.observation_id = candidate.decision_observation_id
    AND decision.subject_id = candidate.subject_id
JOIN read_model.projected_identity AS subject ON subject.entity_id = candidate.subject_id
WHERE candidate.state = 'confirmed' AND candidate.rule_version = 2 AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal
    WHERE withdrawal.id IN (assignment.document_id, claimant.document_id, organization.document_id,
                            decision.document_id, subject.document_id)
) AND NOT EXISTS (
    SELECT FROM (VALUES
        (assignment.source, 'observation', assignment.external_id),
        (assignment.source, 'observation', assignment.source_record_id),
        (claimant.source, 'observation', claimant.external_id),
        (claimant.source, 'observation', claimant.source_record_id),
        (organization.source, 'observation', organization.external_id),
        (organization.source, 'observation', organization.source_record_id),
        (decision.source, 'document', decision.text_id),
        (decision.source, 'document', decision.article_id),
        (decision.source, 'observation', decision.external_id),
        (decision.source, 'observation', decision.source_record_id),
        (subject.source, 'observation', subject.external_id),
        (subject.source, 'observation', subject.source_record_id)
    ) AS key(source, scope, external_id)
    JOIN ingestion.withdrawal AS withdrawal USING (source, scope, external_id)
);
