ALTER VIEW knowledge.senate_affiliation_search_lead RENAME TO pending_professional_affiliation;

CREATE VIEW knowledge.senate_affiliation_search_lead AS
SELECT * FROM knowledge.pending_professional_affiliation;

ALTER TABLE ingestion.collection_schedule ADD COLUMN archive_end date;
