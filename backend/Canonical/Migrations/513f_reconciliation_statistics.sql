-- A full upgrade rebuilds the candidate index in this transaction. Autovacuum
-- cannot see the new rows before the following mandate reconciliation.
ANALYZE knowledge.reconciliation_candidate_evidence;
