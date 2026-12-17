CREATE INDEX document_facts_by_input
    ON knowledge.enrichment_request (input_revision)
    WHERE kind = 'document-facts';
