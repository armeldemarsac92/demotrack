-- Expired leases now belong to EnrichmentQueue, including employer lookups.
DROP FUNCTION IF EXISTS knowledge.queue_employer_names(integer, boolean);
