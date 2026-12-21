-- Only validated selections whose BODACC proof requires another reading are
-- retained. They belong to the exact admitted biographical document and the
-- current acquisition, never to a filesystem path.
CREATE TABLE ingestion.pending_biography_manifest (
    input_id bigint PRIMARY KEY REFERENCES ingestion.document(id) ON DELETE CASCADE,
    capture_id uuid NOT NULL,
    notice jsonb NOT NULL
);

CREATE VIEW ingestion.available_pending_biography_manifest AS
SELECT pending.*
FROM ingestion.pending_biography_manifest pending
JOIN ingestion.document d ON d.id = pending.input_id AND d.source = 'biographies'
WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal w CROSS JOIN LATERAL jsonb_array_elements(pending.notice->'Positions') p
      WHERE w.source = d.source AND w.scope = 'observation'
        AND w.external_id IN ('biographies:person:' || (pending.notice->>'Id'),
            'biographies:position:' || (pending.notice->>'Id') || ':' || (p->>'Id'),
            'biographies:org:' || (pending.notice->>'Id') || ':' || (p->>'OrganizationId')))
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document l
      JOIN ingestion.observation o ON o.id = l.observation_id
      JOIN ingestion.batch b ON b.id = o.batch_id AND b.source = d.source
      WHERE l.document_id = d.id AND (
          EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = b.document_id)
          OR EXISTS (SELECT FROM ingestion.withdrawal w
              WHERE w.source = b.source AND w.scope = 'observation'
                AND w.external_id IN (o.external_id, o.source_record_id))
          OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key k
              JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) = (b.source, k.scope, k.external_id)
              WHERE k.observation_id = o.id)));

CREATE FUNCTION ingestion.discard_pending_biography_manifest() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF NEW.source = 'biographies' THEN
        DELETE FROM ingestion.pending_biography_manifest pending
        WHERE NOT EXISTS (SELECT FROM ingestion.available_pending_biography_manifest allowed WHERE allowed.input_id = pending.input_id);
        IF FOUND AND NOT EXISTS (SELECT FROM ingestion.pending_biography_manifest) THEN
            UPDATE ingestion.biography_capture SET completed = true WHERE source = 'biographies';
        END IF;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER discard_pending_biography_manifest AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW EXECUTE FUNCTION ingestion.discard_pending_biography_manifest();
