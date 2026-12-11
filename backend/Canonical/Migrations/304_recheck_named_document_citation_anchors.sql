SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE TABLE knowledge.named_document_citation_recheck (
    scope text PRIMARY KEY CHECK (scope <> ''),
    changed_peers uuid[] NOT NULL DEFAULT '{}',
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    attempts integer NOT NULL DEFAULT 0,
    failed_at timestamptz
);

-- Only non-citation links can change the preferred citation direction.
CREATE FUNCTION knowledge.queue_named_document_citation_anchors(links knowledge.identity_publication_link[])
RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.named_document_citation_recheck AS request (scope, changed_peers)
    SELECT opinion.scope, array_agg(DISTINCT member.peer)
    FROM unnest(links) AS edge
    CROSS JOIN LATERAL (VALUES (edge.canonical_id, edge.alias_id), (edge.alias_id, edge.canonical_id))
        AS member(id, peer)
    JOIN knowledge.identity AS subject ON subject.id = member.id
        AND (subject.source, subject.kind) = ('hatvp-mobility-opinions', 'person')
    CROSS JOIN LATERAL (VALUES (substring(subject.source_entity_id FROM '^hatvp-mobility-opinions:(.+):subject$')))
        AS opinion(scope)
    WHERE edge.method <> 'named_document_citation' AND opinion.scope IS NOT NULL
    GROUP BY opinion.scope
    ORDER BY opinion.scope
    ON CONFLICT (scope) DO UPDATE SET
        changed_peers = ARRAY(
            SELECT DISTINCT peer FROM unnest(request.changed_peers || EXCLUDED.changed_peers) AS member(peer)
        ),
        next_attempt_at = statement_timestamp(), attempts = 0, failed_at = NULL;
$$;

CREATE FUNCTION knowledge.queue_named_document_citation_after_identity_links() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    -- The link projector holds the publication lock when this trigger runs.
    PERFORM knowledge.queue_named_document_citation_anchors(ARRAY(
        SELECT ROW(alias_id, canonical_id, method)::knowledge.identity_publication_link
        FROM changed_identity_links
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_named_document_citation_identity_link_insert
AFTER INSERT ON knowledge.identity_publication_link
REFERENCING NEW TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_named_document_citation_after_identity_links();

CREATE TRIGGER queue_named_document_citation_identity_link_delete
AFTER DELETE ON knowledge.identity_publication_link
REFERENCING OLD TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_named_document_citation_after_identity_links();

CREATE FUNCTION knowledge.queue_named_document_citation_after_exclusion() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.left_source <> 'hatvp-mobility-opinions' AND NEW.right_source <> 'hatvp-mobility-opinions' THEN
        RETURN NULL;
    END IF;

    -- Revoking a pair can invalidate an anchor without removing its stored link.
    PERFORM pg_advisory_xact_lock(501794120947239668);
    PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));
    PERFORM knowledge.queue_named_document_citation_anchors(ARRAY(
        SELECT edge FROM knowledge.identity AS lhs
        CROSS JOIN knowledge.identity AS rhs
        JOIN knowledge.identity_publication_link AS edge
          ON (edge.canonical_id, edge.alias_id) IN ((lhs.id, rhs.id), (rhs.id, lhs.id))
        WHERE (lhs.source, lhs.kind, lhs.source_entity_id) = (NEW.left_source, 'person', NEW.left_id)
          AND (rhs.source, rhs.kind, rhs.source_entity_id) = (NEW.right_source, 'person', NEW.right_id)
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_named_document_citation_identity_exclusion
AFTER INSERT OR UPDATE OF restored_at ON knowledge.identity_exclusion
FOR EACH ROW EXECUTE FUNCTION knowledge.queue_named_document_citation_after_exclusion();

-- A former direction can already be hidden even though its stored decision survived.
INSERT INTO knowledge.named_document_citation_recheck (scope)
SELECT DISTINCT batch.publication_scope
FROM knowledge.identity_candidate AS decision
CROSS JOIN LATERAL (VALUES (decision.claim_observation_id), (decision.decision_observation_id))
    AS endpoint(observation_id)
JOIN ingestion.observation AS observed ON observed.id = endpoint.observation_id
JOIN ingestion.batch AS batch ON batch.id = observed.batch_id
WHERE (decision.method, decision.rule_version) = ('named_document_citation', 1)
  AND batch.source = 'hatvp-mobility-opinions' AND batch.publication_scope <> '';
