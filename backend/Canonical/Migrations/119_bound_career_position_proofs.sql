CREATE OR REPLACE FUNCTION read_model.career_position_is_public(position_id bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    visible boolean;
    fact record;
BEGIN
    SELECT read_model.graph_edge_is_public(edge) INTO visible
    FROM read_model.graph_edge AS edge WHERE edge.observation_id = position_id AND edge.fact_kind = 'position'
    LIMIT 1;

    IF FOUND THEN
        RETURN visible;
    END IF;

    -- Some documented positions have no graph edge. Resolve their exact row before checking publication.
    SELECT position, detail.position_kind, detail.batch_id, detail.person_key, detail.organization_key,
           batch.source, batch.publication_scope, batch.revision
    INTO fact
    FROM read_model.projected_position AS position
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
    WHERE position.observation_id = position_id;

    IF NOT FOUND THEN
        RETURN false;
    END IF;

    IF read_model.position_source_proofs_are_public(fact.position, fact.position_kind) IS NOT TRUE
       OR NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = position_id)
       OR NOT EXISTS (SELECT FROM read_model.identity AS person WHERE person.entity_id = (fact.position).person_id)
       OR ((fact.position).organization_id IS NOT NULL AND NOT EXISTS (
           SELECT FROM read_model.identity AS organization WHERE organization.entity_id = (fact.position).organization_id
       ))
    THEN
        RETURN false;
    END IF;

    IF fact.publication_scope = '' THEN
        RETURN true;
    END IF;

    RETURN read_model.graph_scope_is_current(fact.source, fact.publication_scope, fact.revision)
       AND EXISTS (
           SELECT FROM ingestion.person_observation AS person
           JOIN ingestion.public_observation AS proof ON proof.id = person.observation_id
           WHERE (person.batch_id, person.source_entity_id) = (fact.batch_id, fact.person_key)
       )
       AND ((fact.position).organization_id IS NULL OR EXISTS (
           SELECT FROM ingestion.organization_observation AS organization
           JOIN ingestion.public_observation AS proof ON proof.id = organization.observation_id
           WHERE (organization.batch_id, organization.source_entity_id) = (fact.batch_id, fact.organization_key)
       ));
END;
$$;
