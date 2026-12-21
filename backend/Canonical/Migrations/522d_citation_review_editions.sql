-- A producer's explicit scope and a single unscoped capture are different keys,
-- even when an adapter names a scope "batch:<uuid>".
CREATE OR REPLACE VIEW knowledge.citation_review_batch AS
    SELECT b.id AS batch_id, b.source,
           coalesce(nullif(b.publication_scope, ''), 'batch:' || b.id::text) AS scope,
           CASE WHEN b.publication_scope = '' THEN b.id END AS capture_id
    FROM ingestion.batch b
    WHERE EXISTS (SELECT FROM ingestion.named_act a WHERE a.batch_id = b.id)
       OR EXISTS (SELECT FROM ingestion.act_registration r WHERE r.batch_id = b.id);

ALTER TABLE knowledge.named_document_citation_recheck
    DROP CONSTRAINT named_document_citation_recheck_pkey,
    ADD COLUMN request_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    ADD COLUMN source text,
    ADD COLUMN capture_id uuid,
    ADD UNIQUE NULLS NOT DISTINCT (source, scope, capture_id),
    ADD CHECK (capture_id IS NULL OR (source IS NOT NULL AND scope = 'batch:' || capture_id::text));

-- Only the historical trigger in migration 304 supplied peers. Restore that
-- producer even when its edition is missing. Other producers sharing its label
-- have their own request. Unattributable legacy work remains unassigned.
WITH legacy AS (
    DELETE FROM knowledge.named_document_citation_recheck RETURNING *
), attributed AS (
    SELECT l.*, CASE WHEN cardinality(changed_peers) > 0 AND
                          to_regclass('knowledge.identity_publication_link') IS NOT NULL
                     THEN 'hatvp-mobility-opinions' END AS peer_source
    FROM legacy l
), keys AS (
    SELECT source, scope, capture_id FROM knowledge.citation_review_batch
    UNION
    SELECT peer_source, scope, NULL::uuid FROM attributed WHERE cardinality(changed_peers) > 0
), requests AS (
    SELECT k.source, a.scope, k.capture_id, a.changed_peers, a.next_attempt_at, a.attempts, a.failed_at,
           cardinality(a.changed_peers) = 0 OR
           (k.source IS NOT DISTINCT FROM a.peer_source AND k.capture_id IS NULL) AS inherit
    FROM attributed a LEFT JOIN keys k USING (scope)
)
INSERT INTO knowledge.named_document_citation_recheck
    (source, scope, capture_id, changed_peers, next_attempt_at, attempts, failed_at)
SELECT source, scope, capture_id, CASE WHEN inherit THEN changed_peers ELSE '{}' END,
       CASE WHEN inherit THEN next_attempt_at ELSE statement_timestamp() END,
       CASE WHEN inherit THEN attempts ELSE 0 END, CASE WHEN inherit THEN failed_at END
FROM requests;

-- Both the ordinary projector and V's publication triggers deliver to this key.
CREATE FUNCTION knowledge.request_citation_review(producer text, edition text, capture uuid, peers uuid[])
RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.named_document_citation_recheck AS prior (source, scope, capture_id, changed_peers)
    VALUES (producer, edition, capture, peers)
    ON CONFLICT (source, scope, capture_id) DO UPDATE SET
        changed_peers = ARRAY(
            SELECT DISTINCT peer FROM unnest(prior.changed_peers || EXCLUDED.changed_peers) peer ORDER BY peer),
        attempts = 0, failed_at = NULL, next_attempt_at = statement_timestamp()
    WHERE prior.failed_at IS NOT NULL OR prior.next_attempt_at > statement_timestamp()
       OR NOT prior.changed_peers @> EXCLUDED.changed_peers;
$$;

-- V also enqueues peers after publication and exclusion. Resolve the actual
-- named observations instead of extracting a scope from a provider's key.
DO $archive$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN RETURN; END IF;
    CREATE OR REPLACE FUNCTION knowledge.queue_named_document_citation_anchors(links knowledge.identity_publication_link[])
    RETURNS void LANGUAGE sql AS $queue$
        SELECT knowledge.request_citation_review(b.source, b.scope, b.capture_id, array_agg(DISTINCT member.peer))
        FROM unnest(links) edge
        CROSS JOIN LATERAL (VALUES (edge.canonical_id, edge.alias_id), (edge.alias_id, edge.canonical_id)) member(id, peer)
        JOIN knowledge.identity_evidence holder ON holder.entity_id = member.id
        JOIN ingestion.named_act a ON a.observation_id = holder.observation_id
        JOIN knowledge.citation_review_batch b USING (batch_id)
        WHERE edge.method <> 'named_document_citation'
        GROUP BY b.source, b.scope, b.capture_id
        ORDER BY b.source, b.scope, b.capture_id;
    $queue$;

    CREATE OR REPLACE FUNCTION knowledge.queue_named_document_citation_after_exclusion() RETURNS trigger
    LANGUAGE plpgsql AS $exclusion$
    BEGIN
        PERFORM pg_advisory_xact_lock(501794120947239668);
        PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));
        PERFORM knowledge.queue_named_document_citation_anchors(ARRAY(
            SELECT edge FROM knowledge.identity lhs CROSS JOIN knowledge.identity rhs
            JOIN knowledge.identity_publication_link edge
                ON (edge.canonical_id, edge.alias_id) IN ((lhs.id, rhs.id), (rhs.id, lhs.id))
            WHERE (lhs.source, lhs.kind, lhs.source_entity_id) = (NEW.left_source, 'person', NEW.left_id)
              AND (rhs.source, rhs.kind, rhs.source_entity_id) = (NEW.right_source, 'person', NEW.right_id)
        ));
        RETURN NULL;
    END;
    $exclusion$;
END;
$archive$;
