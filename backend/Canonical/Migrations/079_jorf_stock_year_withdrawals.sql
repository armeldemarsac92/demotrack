-- A historical "year" withdrawal targets articles from the same stock bytes in its stated years.
CREATE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:[1-8]$') AS match(parts)
        WHERE match.parts[1] = digest
          AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                                                  AND coalesce(match.parts[3], match.parts[2])::integer
    );
$$;

CREATE FUNCTION ingestion.jorf_stock_observation_is_withdrawn(stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = 'jorf' AND withdrawal.scope = 'document'
          AND starts_with(withdrawal.external_id, 'jorf:' || digest || ':year:')
          AND ingestion.jorf_stock_withdrawal_applies(withdrawal.external_id, stock_version, digest, published_on)
    );
$$;


CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT observation.*
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.visibility = 'public'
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

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE (projected.source <> 'jorf' OR EXISTS (
    SELECT FROM ingestion.public_observation AS evidence WHERE evidence.id = projected.observation_id
)) AND NOT EXISTS (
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

CREATE OR REPLACE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator, subject.display_name AS subject_name
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.projected_identity AS subject ON subject.entity_id = projected.subject_id
WHERE NOT EXISTS (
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

CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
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
WHERE candidate.state = 'confirmed' AND candidate.rule_version = 2 AND EXISTS (
    SELECT FROM read_model.nominal_decision AS visible WHERE visible.observation_id = decision.observation_id
) AND NOT EXISTS (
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
