-- These selectors have no callers after the C# decision writer takes over.
-- Keep the publication tables and the historical migrations intact.
DROP FUNCTION knowledge.refresh_citation_members(bigint[]);
DROP FUNCTION knowledge.refresh_dated_mandate_members(uuid[]);
DROP FUNCTION knowledge.refresh_decision_members(text, bigint[]);
