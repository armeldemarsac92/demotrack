-- A private capture has no publication pointer. An admitted scope also needs its public catalogue entry.
CREATE VIEW knowledge.published_revision AS
SELECT source, ''::text AS scope, revision, true AS visible
FROM knowledge.source_projection
UNION ALL
SELECT projected.source, projected.scope, projected.revision,
       starts_with(current_database(), 'demotrack_qualification_') AND EXISTS (
    SELECT FROM ingestion.batch AS batch
    JOIN ingestion.document AS document ON document.id = batch.document_id
    JOIN knowledge.document_analysis_binding AS binding ON binding.admitted_batch_id = batch.id
    CROSS JOIN LATERAL (
        SELECT proof.external_id, proof.document_references FROM read_model.prevention_proof AS proof
        WHERE proof.id = binding.catalogue_observation_id
        LIMIT 1
    ) AS catalogue
    WHERE binding.withdrawn_at IS NULL
      AND (batch.source, batch.publication_scope, batch.revision) =
          (projected.source, projected.scope, projected.revision)
      AND (binding.kind, binding.request_key, binding.document_sha256) =
          (batch.source, batch.publication_scope, document.sha256)
      AND catalogue.external_id = binding.request_key AND document.url = ANY(catalogue.document_references)
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawn
          WHERE withdrawn.source = batch.source AND (
              (withdrawn.scope = 'document' AND withdrawn.external_id IN (document.external_id, document.url, batch.publication_scope))
              OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (document.external_id, batch.publication_scope))
          )
      )
) AS visible
FROM knowledge.scope_projection AS projected;
