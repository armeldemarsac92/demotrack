-- Look up a stored fact by its edge or observation before checking publication.
CREATE FUNCTION read_model.dated_position_fact_is_public(pair knowledge.dated_official_position_fact)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS published
        JOIN knowledge.identity_candidate AS decision ON
            (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version) =
            ((pair).primary_observation_id, (pair).supporting_observation_id, published.method, 1)
            AND (decision.claimant_id, decision.subject_id) = (published.canonical_id, published.alias_id)
            AND decision.state = 'confirmed'
        WHERE (published.canonical_id, published.alias_id, published.method) =
            ((pair).canonical_id, (pair).alias_id, 'official_position_affiliation')
    )
      AND read_model.identity_link_allows_publication((pair).canonical_id, (pair).alias_id)
      AND NOT read_model.identity_link_excluded((pair).canonical_id, (pair).alias_id)
      AND EXISTS (
          SELECT
          FROM read_model.graph_edge AS lead
          JOIN read_model.graph_edge AS support ON support.edge_id = (pair).supporting_edge_id
          JOIN ingestion.position_observation AS lead_position ON lead_position.observation_id = lead.observation_id
          JOIN ingestion.position_observation AS support_position ON support_position.observation_id = support.observation_id
          JOIN ingestion.person_observation AS lead_person
              ON (lead_person.batch_id, lead_person.source_entity_id) = (lead_position.batch_id, lead_position.person_key)
          JOIN ingestion.person_observation AS support_person
              ON (support_person.batch_id, support_person.source_entity_id) = (support_position.batch_id, support_position.person_key)
          JOIN ingestion.organization_observation AS lead_organization
              ON (lead_organization.batch_id, lead_organization.source_entity_id) = (lead_position.batch_id, lead_position.organization_key)
          JOIN ingestion.organization_observation AS support_organization
              ON (support_organization.batch_id, support_organization.source_entity_id) = (support_position.batch_id, support_position.organization_key)
          WHERE (lead.edge_id, lead.observation_id, lead.from_id, lead.to_id) =
              ((pair).primary_edge_id, (pair).primary_observation_id, (pair).canonical_id, (pair).organization_anchor_id)
            AND (support.observation_id, support.from_id, support.to_id) =
              ((pair).supporting_observation_id, (pair).alias_id, (pair).organization_alias_id)
            AND read_model.ordinary_graph_edge_is_public(lead)
            AND read_model.ordinary_graph_edge_is_public(support)
            AND NOT EXISTS (
                SELECT FROM ingestion.observation_document AS linked
                JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                WHERE linked.observation_id IN (lead.observation_id, lead_person.observation_id, lead_organization.observation_id,
                                                support.observation_id, support_person.observation_id, support_organization.observation_id)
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
  );
