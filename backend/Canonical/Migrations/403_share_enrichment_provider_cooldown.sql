CREATE TABLE IF NOT EXISTS knowledge.enrichment_provider_cooldown (
    provider text PRIMARY KEY CHECK (provider <> ''),
    blocked_until timestamptz NOT NULL
);
