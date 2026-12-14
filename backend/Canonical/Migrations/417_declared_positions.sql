-- Standalone declarations are facts about the holder. Only a documented
-- organisation can create an edge. Established schemas already store precision.
ALTER TABLE knowledge.document_support ALTER COLUMN organization_key DROP NOT NULL;

DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_attribute WHERE attrelid = 'ingestion.position_observation'::regclass
               AND attname = 'effective_from_precision' AND NOT attisdropped) THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.position_observation
        ALTER COLUMN organization_key DROP NOT NULL,
        ADD COLUMN effective_from_precision text CHECK (effective_from_precision IN ('year', 'month', 'day')),
        ADD COLUMN effective_to_precision text CHECK (effective_to_precision IN ('year', 'month', 'day'));
    ALTER TABLE knowledge.position ALTER COLUMN organization_id DROP NOT NULL;
    ALTER TABLE read_model.projected_position ALTER COLUMN organization_id DROP NOT NULL;

    CREATE OR REPLACE VIEW read_model.supported_position AS
    SELECT entry.observation_id, entry.person_id, entry.organization_id, detail.title, detail.normalized_title,
           detail.position_kind, detail.temporal_status, proof.observed_on, detail.effective_from, detail.effective_to,
           entry.source, entry.revision, entry.document_id, entry.external_id, proof.locator, proof.assertion_kind,
           proof.document_references
    FROM read_model.projected_position AS entry
    JOIN ingestion.position_observation AS detail ON detail.observation_id = entry.observation_id
    CROSS JOIN LATERAL (
        SELECT * FROM ingestion.public_observation AS proof WHERE proof.id = entry.observation_id LIMIT 1
    ) AS proof
    JOIN read_model.identity AS person ON person.entity_id = entry.person_id
    LEFT JOIN read_model.identity AS organization ON organization.entity_id = entry.organization_id
    WHERE entry.organization_id IS NULL OR organization.entity_id IS NOT NULL;

    CREATE OR REPLACE VIEW read_model.graph_fact AS
    SELECT p.person_id AS from_id, p.organization_id AS to_id,
           CASE WHEN p.position_kind IN ('administrative_assignment', 'parliamentary_mandate', 'public_mandate', 'elected_mandate')
                    THEN 'HOLDS_OFFICE_AT'
                WHEN p.position_kind IN ('management', 'registered_management') THEN 'MANAGES'
                WHEN p.position_kind = 'lobbying_representative' THEN 'REPRESENTS'
                ELSE 'HOLDS_POSITION_AT' END AS relationship_type,
           'position'::text AS fact_kind, p.observation_id, p.source, p.revision, p.title,
           p.effective_from, p.effective_to,
           coalesce(d.effective_from_precision, CASE WHEN p.effective_from IS NOT NULL THEN 'day' END) AS effective_from_precision,
           coalesce(d.effective_to_precision, CASE WHEN p.effective_to IS NOT NULL THEN 'day' END) AS effective_to_precision,
           p.observed_on, p.assertion_kind, p.locator, p.document_id, p.external_id, batch.publication_scope
    FROM read_model.supported_position AS p
    JOIN ingestion.position_observation AS d ON d.observation_id = p.observation_id
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (p.source, p.revision)
    WHERE p.organization_id IS NOT NULL AND p.temporal_status <> 'planned';
END;
$$;
