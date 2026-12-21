-- A restored catalogue may populate filing_check in the same transaction
-- that changes its primary key. Finish checking the copied document links
-- before that DDL, then keep the usual deferred checks for later writes.
SET CONSTRAINTS ingestion.filing_check_reference_id_document_id_fkey IMMEDIATE;
SET CONSTRAINTS ingestion.filing_check_reference_id_document_id_fkey DEFERRED;
