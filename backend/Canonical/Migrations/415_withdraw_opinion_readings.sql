-- "source" is the journal whose withdrawal must purge this input, including a parent catalogue.
CREATE OR REPLACE VIEW ingestion.document_reading_restriction AS
SELECT d.source, d.id
FROM ingestion.document_reading_key AS d
JOIN ingestion.withdrawal AS w ON w.source = d.source
WHERE (w.scope = 'document' AND w.external_id = ANY(d.document_keys))
   OR (d.analysis_input -> 'Aliases') ? (w.scope || ':' || w.external_id)
UNION ALL
SELECT w.source, d.id
FROM ingestion.document d
JOIN ingestion.withdrawal w ON w.source IN ('ethics', 'hatvp-mobility-opinions')
WHERE d.source = 'hatvp-mobility-opinions' AND d.analysis_input ->> 'Contract' = 'document-v1'
  AND d.analysis_input ? 'CatalogueKey'
  AND CASE w.source
    WHEN 'ethics' THEN
        (w.scope = 'observation' AND w.external_id = d.analysis_input ->> 'CatalogueKey')
        OR (w.scope = 'document' AND w.external_id = d.analysis_input ->> 'CatalogueSha256')
        OR EXISTS (
            SELECT FROM ingestion.observation o
            JOIN ingestion.ethics_opinion_observation e ON e.observation_id = o.id
            JOIN ingestion.batch edition ON edition.id = o.batch_id
            JOIN ingestion.document catalogue ON catalogue.id = edition.document_id
            WHERE catalogue.sha256 = d.analysis_input ->> 'CatalogueSha256'
              AND o.external_id = d.analysis_input ->> 'CatalogueKey' AND e.reference_url = d.url
              AND knowledge.hatvp_analysis_withdrawal_matches(o.id, o.external_id, d.version, d.sha256,
                  w.source, w.scope, w.external_id))
    ELSE knowledge.hatvp_analysis_binding_withdrawal_matches(NULL, d.analysis_input ->> 'CatalogueKey',
        d.version, d.sha256, NULL, w.source, w.scope, w.external_id)
  END;

UPDATE ingestion.document SET analysis_input = NULL WHERE id IN (
    SELECT id FROM ingestion.document_reading_restriction WHERE source IN ('ethics', 'hatvp-mobility-opinions'));

-- A new snapshot can contain positions independently supported by earlier readings.
-- Only verified positions of the same PDF and publication scope can carry evidence forward.
CREATE TABLE knowledge.position_proof (
    observation_id bigint NOT NULL REFERENCES ingestion.position_observation(observation_id) ON DELETE CASCADE,
    admitted_batch_id uuid NOT NULL REFERENCES ingestion.batch(id),
    starts date,
    ends date,
    PRIMARY KEY (observation_id, admitted_batch_id)
);
CREATE INDEX position_proof_batch_idx ON knowledge.position_proof(admitted_batch_id);

CREATE FUNCTION knowledge.link_position_proofs(import_id uuid, previous_revision bigint, approved jsonb)
RETURNS void LANGUAGE sql AS $$
    WITH incoming AS (
        SELECT o.id, o.external_id, b.source, b.publication_scope, d.sha256
        FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
        JOIN ingestion.observation o ON o.batch_id = b.id
        WHERE b.id = import_id AND o.kind = 'position' AND o.visibility = 'public'
    )
    INSERT INTO knowledge.position_proof (observation_id, admitted_batch_id, starts, ends)
    SELECT i.id, import_id, a.starts, a.ends
    FROM incoming i JOIN jsonb_to_recordset(approved) AS a(id text, starts date, ends date) ON a.id = i.external_id
    UNION ALL
    SELECT i.id, coalesce(proof.admitted_batch_id, b.id),
           CASE WHEN proof.observation_id IS NULL THEN p.effective_from ELSE proof.starts END,
           CASE WHEN proof.observation_id IS NULL THEN p.effective_to ELSE proof.ends END
    FROM incoming i JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) =
        (i.source, i.publication_scope, previous_revision)
    JOIN ingestion.document d ON d.id = b.document_id AND d.sha256 = i.sha256
    JOIN ingestion.observation o ON o.batch_id = b.id AND o.external_id = i.external_id AND o.visibility = 'public'
    JOIN ingestion.position_observation p ON p.observation_id = o.id
    LEFT JOIN knowledge.position_proof proof ON proof.observation_id = o.id
    WHERE EXISTS (SELECT FROM knowledge.document_analysis_binding binding
                  WHERE binding.admitted_batch_id = coalesce(proof.admitted_batch_id, b.id) AND binding.withdrawn_at IS NULL);
$$;

-- A private capture has no publication pointer. An admitted scope also needs its public catalogue entry.
CREATE OR REPLACE VIEW knowledge.published_revision AS
SELECT source, ''::text AS scope, revision, true AS visible
FROM knowledge.source_projection
UNION ALL
SELECT projected.source, projected.scope, projected.revision,
       starts_with(current_database(), 'demotrack_qualification_') AND
       CASE WHEN starts_with(projected.scope, 'reading:') THEN EXISTS (
           SELECT FROM knowledge.document_support s
           JOIN ingestion.batch b ON (b.source, b.publication_scope) = (s.source, s.scope)
           JOIN ingestion.observation o ON (o.batch_id, o.external_id) = (b.id, s.external_id)
           WHERE (s.source, s.scope, b.revision) = (projected.source, projected.scope, projected.revision)
             AND s.withdrawn_at IS NULL AND o.visibility = 'public')
       ELSE EXISTS (
    SELECT FROM ingestion.batch AS batch
    JOIN ingestion.document AS document ON document.id = batch.document_id
    CROSS JOIN LATERAL (
        SELECT batch.id
        UNION ALL
        SELECT proof.admitted_batch_id FROM ingestion.observation o
        JOIN knowledge.position_proof proof ON proof.observation_id = o.id
        WHERE o.batch_id = batch.id AND o.visibility = 'public' AND proof.admitted_batch_id <> batch.id
    ) AS support
    JOIN knowledge.document_analysis_binding AS binding ON binding.admitted_batch_id = support.id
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
) END AS visible
FROM knowledge.scope_projection AS projected;


-- A revoked reading invalidates only the positions and dates for which it was the last witness.
CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawn_mandate() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    IF EXISTS (SELECT FROM knowledge.document_analysis_binding
               WHERE admitted_batch_id = OLD.admitted_batch_id AND withdrawn_at IS NULL) THEN
        RETURN NULL;
    END IF;
    FOR affected IN
        SELECT DISTINCT b.id, b.source, b.publication_scope, b.revision
        FROM knowledge.position_proof lost
        JOIN ingestion.observation o ON o.id = lost.observation_id
        JOIN ingestion.batch b ON b.id = o.batch_id
        WHERE lost.admitted_batch_id = OLD.admitted_batch_id
    LOOP
        DELETE FROM knowledge.position_proof p USING ingestion.observation o
        WHERE p.admitted_batch_id = OLD.admitted_batch_id AND p.observation_id = o.id AND o.batch_id = affected.id;

        UPDATE ingestion.observation o SET visibility = 'restricted'
        WHERE o.batch_id = affected.id AND o.visibility = 'public' AND NOT EXISTS (
            SELECT FROM ingestion.position_observation p
            JOIN knowledge.position_proof proof ON proof.observation_id = p.observation_id
            WHERE p.batch_id = o.batch_id AND
                (o.id = p.observation_id OR o.external_id IN (p.person_key, p.organization_key)));

        WITH dates AS (
            SELECT p.observation_id, max(proof.starts) AS starts, max(proof.ends) AS ends
            FROM ingestion.position_observation p JOIN knowledge.position_proof proof USING (observation_id)
            WHERE p.batch_id = affected.id GROUP BY p.observation_id
        )
        UPDATE ingestion.position_observation p
        SET effective_from = d.starts, effective_to = d.ends,
            mandate_basis = NULL, mandate_role = NULL, mandate_authorities = NULL
        FROM dates d WHERE d.observation_id = p.observation_id
          AND (p.effective_from, p.effective_to) IS DISTINCT FROM (d.starts, d.ends);

        IF EXISTS (SELECT FROM knowledge.scope_projection
                   WHERE (source, scope, revision) = (affected.source, affected.publication_scope, affected.revision)) THEN
            PERFORM read_model.refresh_scoped_graph_edges(affected.source, affected.revision, affected.revision);
        END IF;
        IF affected.id <> OLD.admitted_batch_id THEN
            PERFORM knowledge.reconcile_mandates(ARRAY[affected.id]);
        END IF;
    END LOOP;
    PERFORM knowledge.reconcile_mandates(ARRAY[NEW.admitted_batch_id]);
    RETURN NULL;
END;
$$;
