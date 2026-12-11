CREATE TABLE ingestion.observation_document (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation (id),
    document_id bigint NOT NULL REFERENCES ingestion.document (id)
);
