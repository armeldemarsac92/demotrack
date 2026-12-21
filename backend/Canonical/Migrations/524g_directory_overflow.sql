-- The internal audit includes excluded comparisons. The public limit counts
-- only directly visible people, after exclusions and grouping on evidence.
ALTER TABLE knowledge.identity_candidate_review
    ADD COLUMN public_overflow boolean NOT NULL DEFAULT false;

UPDATE knowledge.identity_audit_cursor SET inputs = NULL;
