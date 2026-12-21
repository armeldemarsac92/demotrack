-- V4 compares the admissible observations of a confirmed person. Old samples
-- cannot tell us which spelling supported the owner side of a comparison.
UPDATE knowledge.identity_audit_cursor
SET last_id = NULL, last_bucket = NULL, inputs = NULL, started_at = '-infinity'
WHERE singleton;
