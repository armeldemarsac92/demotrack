-- A newer accepted edition can temporarily hide otherwise admissible evidence.
CREATE FUNCTION read_model.edition_awaits_projection(source_key text, scope_key text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT CASE WHEN scope_key = '' THEN NOT EXISTS (
        SELECT FROM knowledge.source_projection AS projected
        WHERE projected.source = source_key
          AND read_model.source_edition_is_current(projected.source, projected.revision)
    ) ELSE EXISTS (
        SELECT FROM ingestion.source_scope AS accepted
        LEFT JOIN knowledge.scope_projection AS projected USING (source, scope)
        WHERE (accepted.source, accepted.scope) = (source_key, scope_key)
          AND accepted.revision IS DISTINCT FROM projected.revision
    ) END;
$$;

CREATE OR REPLACE FUNCTION knowledge.official_affiliation_pending_claimants(method_key text, version integer, claimants uuid[])
RETURNS SETOF uuid LANGUAGE sql STABLE AS $$
    -- The recorded position identifies the origin. Its revision may already have been replaced.
    SELECT DISTINCT candidate.claimant_id
    FROM knowledge.identity_candidate AS candidate
    CROSS JOIN LATERAL (VALUES (candidate.claim_observation_id), (candidate.decision_observation_id))
        AS endpoint(observation_id)
    JOIN ingestion.position_observation AS position ON position.observation_id = endpoint.observation_id
    JOIN ingestion.batch AS origin ON origin.id = position.batch_id
    WHERE (candidate.method, candidate.rule_version) = (method_key, version)
      AND candidate.state <> 'superseded' AND candidate.claimant_id = ANY(claimants)
      AND read_model.edition_awaits_projection(origin.source, origin.publication_scope);
$$;

-- An intermediate projection can replace an edge before the last accepted
-- edition runs. Use the observations retained with the competing fact.
CREATE FUNCTION read_model.dated_position_fact_waits_for_projection(pair knowledge.dated_official_position_fact)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version) =
              ((pair).primary_observation_id, (pair).supporting_observation_id, 'official_position_affiliation', 1)
          AND (decision.claimant_id, decision.subject_id) = ((pair).canonical_id, (pair).alias_id)
          AND decision.state = 'confirmed'
    )
      AND NOT read_model.identity_link_excluded((pair).canonical_id, (pair).alias_id)
      AND EXISTS (
          SELECT
          FROM ingestion.position_observation AS position
          JOIN ingestion.batch AS origin ON origin.id = position.batch_id
          WHERE position.observation_id IN ((pair).primary_observation_id, (pair).supporting_observation_id)
            AND read_model.edition_awaits_projection(origin.source, origin.publication_scope)
      )
      AND 2 = (
          SELECT count(DISTINCT position.observation_id)
          FROM ingestion.position_observation AS position
          JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
              (position.batch_id, position.person_key)
          JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id) =
              (position.batch_id, position.organization_key)
          WHERE position.observation_id IN ((pair).primary_observation_id, (pair).supporting_observation_id)
            AND NOT EXISTS (
                SELECT FROM (VALUES (position.observation_id), (person.observation_id), (organization.observation_id)) AS proof(id)
                WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id))
                   OR EXISTS (
                       SELECT FROM ingestion.observation_document AS linked
                       JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                       WHERE linked.observation_id = proof.id
                   )
            )
      );
$$;

CREATE OR REPLACE VIEW read_model.current_dated_official_position_fact AS
SELECT pair.*
FROM knowledge.dated_official_position_fact AS pair
WHERE read_model.dated_position_fact_is_public(pair)
  AND NOT EXISTS (
      SELECT FROM knowledge.dated_official_position_fact AS competing
      WHERE competing.supporting_observation_id = pair.supporting_observation_id
        AND competing.primary_edge_id <> pair.primary_edge_id
        AND (read_model.dated_position_fact_is_public(competing)
             OR read_model.dated_position_fact_waits_for_projection(competing))
  );
