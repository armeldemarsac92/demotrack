-- Select source visibility from the bound observation of an affected identity.
CREATE OR REPLACE FUNCTION read_model.refresh_scoped_identity_representatives(entities uuid[])
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    PERFORM FROM knowledge.identity WHERE id = ANY(entities) ORDER BY id FOR NO KEY UPDATE;

    WITH selected AS MATERIALIZED (
        SELECT DISTINCT ON (binding.entity_id)
               binding.entity_id, detail.kind, btrim(detail.display_name) AS display_name, detail.normalized_name,
               proof.id AS observation_id, proof.source_record_id, proof.external_id, batch.source, detail.source_entity_id,
               batch.revision, document.id AS document_id, document.external_id AS document_key
        FROM knowledge.identity_evidence AS binding
        JOIN knowledge.identity_observation AS detail ON detail.observation_id = binding.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        CROSS JOIN LATERAL (
            SELECT visible.*
            FROM ingestion.observation_visible_at_source AS visible
            WHERE (visible.id, visible.batch_id) = (binding.observation_id, batch.id)
            LIMIT 1
        ) AS proof
        WHERE binding.entity_id = ANY(entities) AND batch.publication_scope <> ''
          AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
              WHERE linked.observation_id = proof.id
          )
        -- Prefer public proofs. A locally valid edition can become readable again when its catalogue catches up.
        ORDER BY binding.entity_id, EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id)) DESC,
                 batch.revision DESC, proof.id DESC
    ), removed AS (
        DELETE FROM read_model.projected_identity AS present
        USING ingestion.batch AS batch
        WHERE present.entity_id = ANY(entities) AND (batch.source, batch.revision) = (present.source, present.revision)
          AND batch.publication_scope <> '' AND NOT EXISTS (SELECT FROM selected WHERE entity_id = present.entity_id)
    )
    INSERT INTO read_model.projected_identity AS present
        (entity_id, kind, display_name, normalized_name, observation_id, source_record_id, external_id,
         source, source_entity_id, revision, document_id, document_key)
    SELECT * FROM selected
    ON CONFLICT (entity_id) DO UPDATE
    SET display_name = EXCLUDED.display_name, normalized_name = EXCLUDED.normalized_name,
        observation_id = EXCLUDED.observation_id, source_record_id = EXCLUDED.source_record_id,
        external_id = EXCLUDED.external_id, revision = EXCLUDED.revision,
        document_id = EXCLUDED.document_id, document_key = EXCLUDED.document_key
    WHERE present.observation_id <> EXCLUDED.observation_id AND (
        EXISTS (
            SELECT FROM ingestion.batch AS batch
            WHERE (batch.source, batch.revision) = (present.source, present.revision) AND batch.publication_scope <> ''
        ) OR NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(present.observation_id))
    );
END;
$$;
