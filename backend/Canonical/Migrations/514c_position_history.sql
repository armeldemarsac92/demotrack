-- The downloaded edition and the public collection are the same document
-- until the collection also carries observations from other editions.
CREATE TABLE ingestion.position_snapshot (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch(id),
    input_document_id bigint NOT NULL REFERENCES ingestion.document(id),
    corrections jsonb NOT NULL CHECK (jsonb_typeof(corrections) = 'array')
);
CREATE INDEX position_snapshot_input ON ingestion.position_snapshot(input_document_id);

CREATE VIEW ingestion.snapshot_receipt AS
SELECT b.id, b.source, b.revision, b.publication_scope, b.publication_mode, b.contract_version,
       b.last_confirmed_at, coalesce(s.input_document_id, b.document_id) AS document_id
FROM ingestion.batch b
LEFT JOIN ingestion.position_snapshot s ON s.batch_id = b.id;

-- An admission refers directly to a released original. Copies never act as
-- their own source. A delivery receipt alone does not grant publication.
CREATE TABLE ingestion.position_history (
    observation_id bigint PRIMARY KEY,
    batch_id uuid NOT NULL REFERENCES ingestion.position_snapshot(batch_id),
    origin_id bigint NOT NULL,
    origin_batch uuid NOT NULL REFERENCES knowledge.snapshot_publication(batch_id),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation(id, batch_id) ON DELETE CASCADE,
    FOREIGN KEY (origin_id, origin_batch) REFERENCES ingestion.observation(id, batch_id),
    UNIQUE (batch_id, origin_id),
    CHECK (origin_batch <> batch_id)
);
CREATE INDEX position_history_origin ON ingestion.position_history(origin_id);

CREATE VIEW read_model.admitted_origin AS
SELECT h.observation_id, h.origin_id, b.revision
FROM ingestion.position_history h JOIN ingestion.batch b ON b.id = h.origin_batch;

-- A participant present both in the incoming roster and in a historical
-- episode normally uses the contemporary name. If that roster is withdrawn,
-- only the still-public episode can supply a replacement.
CREATE FUNCTION read_model.project_historical_participants(incoming uuid) RETURNS void LANGUAGE sql AS $$
    WITH missing AS MATERIALIZED (
        SELECT h.origin_batch, endpoint.entity_id
        FROM ingestion.position_history h
        JOIN knowledge.position p ON p.observation_id = h.observation_id
        CROSS JOIN LATERAL (VALUES (p.person_id), (p.organization_id)) endpoint(entity_id)
        WHERE h.batch_id = incoming
          AND NOT EXISTS (SELECT FROM read_model.projected_identity i WHERE i.entity_id = endpoint.entity_id)
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = h.observation_id OFFSET 0)
    )
    INSERT INTO read_model.projected_identity (entity_id, kind, display_name, normalized_name, observation_id,
        external_id, source_record_id, source, source_entity_id, revision, document_id, document_key)
    SELECT DISTINCT ON (m.entity_id) m.entity_id, party.kind, btrim(party.display_name), party.normalized_name, proof.id,
           proof.external_id, proof.source_record_id, b.source, party.source_entity_id, b.revision, d.id, d.external_id
    FROM missing m JOIN ingestion.batch b ON b.id = incoming
    JOIN ingestion.batch origin ON origin.id = m.origin_batch AND origin.source = b.source
    JOIN knowledge.identity_evidence e ON e.entity_id = m.entity_id
    JOIN knowledge.identity_observation party ON (party.observation_id, party.batch_id) = (e.observation_id, origin.id)
    CROSS JOIN LATERAL (
        SELECT * FROM ingestion.public_observation WHERE id = party.observation_id LIMIT 1
    ) proof
    LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
    JOIN ingestion.document d ON d.id = coalesce(linked.document_id, origin.document_id)
    WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
    ORDER BY m.entity_id, origin.revision DESC, proof.id;
$$;

-- V required all graph participants to come from the same downloaded file.
-- Keep its existing guards. An explicitly admitted episode can instead cite
-- an older, still-public participant after the new roster is withdrawn.
DO $historical$
DECLARE
    edge_check regprocedure := to_regprocedure('read_model.graph_edge_is_public(read_model.graph_edge)');
    boundary text := 'IF (edge).relationship_type = ''EMPLOYED_BY'' THEN';
    body text;
BEGIN
    IF edge_check IS NULL THEN RETURN; END IF;
    body := pg_get_functiondef(edge_check);
    IF strpos(body, boundary) = 0 THEN RAISE EXCEPTION 'Missing graph edge guard'; END IF;
    EXECUTE replace(body, boundary, $admit$
            IF edge.fact_kind = 'position' AND EXISTS (
                SELECT FROM ingestion.position_history h WHERE h.observation_id = edge.observation_id
            ) THEN
                RETURN read_model.source_edition_is_current(edge.source, edge.revision) AND EXISTS (
                    SELECT FROM read_model.supported_position p
                    JOIN ingestion.position_history h USING (observation_id)
                    JOIN ingestion.batch b ON b.id = h.batch_id
                    WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                          (edge.observation_id, edge.from_id, edge.to_id, edge.document_id)
                      AND (b.source, b.revision, b.document_id) = (edge.source, edge.revision, edge.document_id)
                      AND p.temporal_status <> 'planned'
                      AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = h.origin_id)
                      AND 2 = (
                          SELECT count(*) FROM read_model.projected_identity i
                          JOIN LATERAL (
                              SELECT FROM ingestion.public_observation WHERE id = i.observation_id LIMIT 1
                          ) proof ON true
                          WHERE i.entity_id IN (edge.from_id, edge.to_id)
                            AND (i.source, i.revision) = (b.source, b.revision))
                );
            END IF;
            $admit$ || boundary);
END;
$historical$;

CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawal(removed ingestion.withdrawal, include_direct boolean)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        WITH current AS MATERIALIZED (
            -- A collection can attach thousands of rows to the same file.
            -- One archive key selects all its affected blocks. Each candidate
            -- still has to satisfy its own live observation and attachment.
            SELECT live.id, CASE WHEN removed.scope = 'document' AND (
                b.publication_mode = 'overlapping' OR EXISTS (
                    SELECT FROM ingestion.position_snapshot s WHERE s.batch_id = live.id)
            ) THEN d.external_id END AS archive
            FROM knowledge.maintained_batch live
            JOIN ingestion.batch b ON b.id = live.id
            JOIN ingestion.document d ON d.id = b.document_id
            WHERE live.source = removed.source
        ), documents AS (
            SELECT id FROM ingestion.withdrawn_document
            WHERE removed.scope = 'document' AND source = removed.source AND withdrawal_key = removed.external_id
        ), keys AS (
            SELECT current.id, removed.scope AS scope, removed.external_id AS key FROM current
            WHERE include_direct AND removed.scope = 'observation'
            UNION
            SELECT current.id, 'document', document.external_id
            FROM current JOIN ingestion.batch AS batch ON batch.id = current.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            JOIN documents ON documents.id = document.id
            WHERE include_direct OR document.external_id <> removed.external_id
            UNION
            SELECT current.id, CASE WHEN current.archive IS NULL THEN 'observation' ELSE 'document' END,
                   coalesce(current.archive, proof.external_id)
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM documents
                JOIN ingestion.observation_document AS linked ON linked.document_id = documents.id
            ) AS alias
            JOIN ingestion.observation AS proof ON proof.id = alias.observation_id
            JOIN current ON current.id = proof.batch_id
        )
        SELECT array_agg(id) AS batches, scope, key FROM keys GROUP BY scope, key
    LOOP
        PERFORM knowledge.refresh_legal_units(affected.batches, NULL, affected.scope, affected.key);
        PERFORM knowledge.reconcile_mandates(affected.batches, affected.scope, affected.key);
    END LOOP;
END;
$$;
