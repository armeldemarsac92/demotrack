-- A month and its first day have the same stored date. Only a reading that
-- certified both days independently can support a dated mandate.
ALTER TABLE knowledge.position_proof ADD COLUMN mandate boolean NOT NULL DEFAULT false;

UPDATE knowledge.position_proof proof SET mandate = true
FROM ingestion.observation current_position
JOIN ingestion.observation original ON original.external_id = current_position.external_id
JOIN ingestion.position_observation p ON p.observation_id = original.id AND p.mandate_basis = 'Exercise'
WHERE current_position.id = proof.observation_id AND original.batch_id = proof.admitted_batch_id
  AND (p.effective_from, p.effective_to) = (proof.starts, proof.ends);

CREATE OR REPLACE FUNCTION knowledge.link_position_proofs(import_id uuid, previous_revision bigint, approved jsonb)
RETURNS void LANGUAGE sql AS $$
    WITH incoming AS (
        SELECT o.id, o.external_id, b.source, b.publication_scope, d.sha256
        FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
        JOIN ingestion.observation o ON o.batch_id = b.id
        WHERE b.id = import_id AND o.kind = 'position' AND o.visibility = 'public'
    )
    INSERT INTO knowledge.position_proof (observation_id, admitted_batch_id, starts, ends, mandate)
    SELECT i.id, import_id, a.starts, a.ends, coalesce(a.mandate, false)
    FROM incoming i JOIN jsonb_to_recordset(approved) AS a(id text, starts date, ends date, mandate boolean) ON a.id = i.external_id
    UNION ALL
    SELECT i.id, coalesce(proof.admitted_batch_id, b.id),
           CASE WHEN proof.observation_id IS NULL THEN p.effective_from ELSE proof.starts END,
           CASE WHEN proof.observation_id IS NULL THEN p.effective_to ELSE proof.ends END,
           coalesce(proof.mandate, p.mandate_basis IS NOT NULL)
    FROM incoming i JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) =
        (i.source, i.publication_scope, previous_revision)
    JOIN ingestion.document d ON d.id = b.document_id AND d.sha256 = i.sha256
    JOIN ingestion.observation o ON o.batch_id = b.id AND o.external_id = i.external_id AND o.visibility = 'public'
    JOIN ingestion.position_observation p ON p.observation_id = o.id
    LEFT JOIN knowledge.position_proof proof ON proof.observation_id = o.id
    WHERE EXISTS (SELECT FROM knowledge.document_analysis_binding binding
                  WHERE binding.admitted_batch_id = coalesce(proof.admitted_batch_id, b.id) AND binding.withdrawn_at IS NULL);
$$;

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
            SELECT p.observation_id, max(proof.starts) AS starts, max(proof.ends) AS ends,
                   bool_or(proof.mandate) AS mandate
            FROM ingestion.position_observation p JOIN knowledge.position_proof proof USING (observation_id)
            WHERE p.batch_id = affected.id GROUP BY p.observation_id
        )
        UPDATE ingestion.position_observation p
        SET effective_from = d.starts, effective_to = d.ends,
            mandate_basis = NULL, mandate_role = NULL, mandate_authorities = NULL
        FROM dates d WHERE d.observation_id = p.observation_id
          AND ((p.effective_from, p.effective_to) IS DISTINCT FROM (d.starts, d.ends)
               OR (p.mandate_basis IS NOT NULL AND NOT d.mandate));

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
