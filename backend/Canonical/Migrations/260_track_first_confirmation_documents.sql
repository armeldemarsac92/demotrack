ALTER TABLE ingestion.document
    ADD COLUMN introduction_origin text CHECK (introduction_origin IN ('manual_import', 'scheduled_collection'));

CREATE VIEW knowledge.identity_first_confirmation_documents AS
WITH inputs AS (
    SELECT DISTINCT first.transition_id, input.document_id
    FROM knowledge.identity_first_confirmation AS first
    LEFT JOIN knowledge.hatvp_parliament_decision_evidence AS proof USING (transition_id)
    -- Older confirmations may lack the archived catalogue edition or the entire proof.
    CROSS JOIN LATERAL (VALUES (proof.xml_document_id), (proof.index_document_id)) AS input(document_id)
    WHERE first.method = 'exact_hatvp_parliament_declaration'
)
SELECT input.transition_id, input.document_id,
       document.introduction_origin AS execution_origin,
       document.introduction_origin = 'manual_import' AS operator_input
FROM inputs AS input
LEFT JOIN ingestion.document AS document ON document.id = input.document_id;
