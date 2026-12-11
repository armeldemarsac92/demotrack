CREATE FUNCTION knowledge.documentary_projection_input(requested_batch uuid)
RETURNS TABLE (
    batch_id uuid, accepted_at timestamptz, event_id uuid, received_at timestamptz,
    execution_origin text, applied_projection_generation bigint
)
LANGUAGE sql STABLE STRICT AS $$
    SELECT batch.id, batch.accepted_at, accepted.event_id, receipt.received_at,
           introduction.execution_origin, receipt.applied_projection_generation
    FROM ingestion.batch AS batch
    LEFT JOIN ingestion.batch_origin AS introduction ON introduction.batch_id = batch.id AND introduction.introduced
    LEFT JOIN LATERAL (
        SELECT (array_agg(event.event_id))[1] AS event_id
        FROM events.event_journal AS event
        WHERE (event.import_id, event.source, event.revision) = (batch.id, batch.source, batch.revision)
          AND event.event_type = 'observation_batch_accepted'
        HAVING count(*) = 1
    ) AS accepted ON true
    LEFT JOIN events.consumer_receipts AS receipt
        ON receipt.event_id = accepted.event_id AND receipt.consumer_name = 'canonical_identity'
    WHERE batch.id = $1;
$$;

-- A documentary admission has several necessary inputs. Expand each original
-- observation, plus any attached or reused document it read, from the archived group.
CREATE FUNCTION knowledge.documentary_batch_parent_inputs(requested_batch uuid)
RETURNS TABLE (batch_id uuid, event_id uuid) LANGUAGE sql STABLE STRICT AS $$
    WITH documentary AS MATERIALIZED (
        SELECT admission.anchor_event_id, admission.context_event_ids, admission.context_observation_ids,
               admission.proof_groups
        FROM ingestion.batch_documentary_admission AS admission
        WHERE admission.batch_id = $1
    ), witness_ids AS (
        SELECT input.id::bigint AS observation_id
        FROM documentary AS admission
        CROSS JOIN LATERAL jsonb_array_elements(admission.proof_groups) AS group_proof(ids)
        CROSS JOIN LATERAL jsonb_array_elements_text(group_proof.ids) AS input(id)
        UNION
        SELECT input.id
        FROM documentary AS admission
        CROSS JOIN LATERAL unnest(admission.context_observation_ids) AS input(id)
    ), witnesses AS MATERIALIZED (
        SELECT observed.id AS observation_id, observed.batch_id
        FROM witness_ids AS witness
        LEFT JOIN ingestion.observation AS observed ON observed.id = witness.observation_id
    )
    SELECT event.import_id, admission.anchor_event_id
    FROM documentary AS admission
    LEFT JOIN events.event_journal AS event ON event.event_id = admission.anchor_event_id
    UNION
    SELECT event.import_id, context.event_id
    FROM documentary AS admission
    CROSS JOIN LATERAL unnest(admission.context_event_ids) AS context(event_id)
    LEFT JOIN events.event_journal AS event ON event.event_id = context.event_id
    UNION
    SELECT witness.batch_id, NULL::uuid FROM witnesses AS witness
    UNION
    SELECT introduction.batch_id, NULL::uuid
    FROM witnesses AS witness
    JOIN ingestion.batch AS batch ON batch.id = witness.batch_id
    LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = witness.observation_id
    CROSS JOIN LATERAL (VALUES (linked.document_id, true), (batch.document_id, batch.reused_main_document))
        AS document(id, linked_or_reused)
    LEFT JOIN ingestion.document_batch_introduction AS introduction ON introduction.document_id = document.id
    WHERE document.id IS NOT NULL
      AND (document.linked_or_reused OR introduction.batch_id <> batch.id
           OR (document.linked_or_reused IS NULL AND introduction.batch_id IS NULL))
    UNION
    -- An opinion download has one admission from the catalogue.
    SELECT event.import_id, admission.admission_event_id
    FROM ingestion.batch_enrichment_admission AS admission
    JOIN ingestion.batch AS batch ON batch.id = admission.batch_id AND batch.source = 'hatvp-mobility-opinions'
    LEFT JOIN events.event_journal AS event ON event.event_id = admission.admission_event_id AND event.source = 'ethics'
    WHERE admission.batch_id = $1 AND NOT EXISTS (SELECT FROM documentary);
$$;

-- An earlier receipt is required for every automatic edge. An earlier known
-- manual introduction still establishes operator involvement without a receipt.
CREATE FUNCTION knowledge.documentary_batch_operator_input(requested_batch uuid, as_of timestamptz DEFAULT NULL)
RETURNS boolean LANGUAGE sql STABLE AS $$
    WITH RECURSIVE lineage AS (
        SELECT input.*, (input.received_at <= coalesce($2, 'infinity'::timestamptz)) IS TRUE AS applied_before_use
        FROM knowledge.documentary_projection_input($1) AS input
        WHERE input.accepted_at <= coalesce($2, 'infinity'::timestamptz)
        UNION
        SELECT parent.*, (parent.received_at < child.accepted_at) IS TRUE
        FROM lineage AS child
        LEFT JOIN LATERAL knowledge.documentary_batch_parent_inputs(child.batch_id) AS edge ON true
        LEFT JOIN LATERAL knowledge.documentary_projection_input(edge.batch_id) AS parent
            ON (edge.event_id IS NULL OR edge.event_id = parent.event_id)
            AND parent.accepted_at < child.accepted_at
        WHERE child.execution_origin = 'worker_enrichment'
    )
    SELECT CASE
        WHEN bool_or((execution_origin IN ('manual_import', 'cli_enrichment')
                      OR applied_before_use AND applied_projection_generation > 0) IS TRUE) THEN true
        WHEN bool_and((applied_before_use
                       AND execution_origin IN ('scheduled_collection', 'worker_enrichment')
                       AND applied_projection_generation = 0) IS TRUE) THEN false
    END
    FROM lineage;
$$;
