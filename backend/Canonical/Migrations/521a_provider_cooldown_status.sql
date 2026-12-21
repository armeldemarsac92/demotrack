ALTER TABLE knowledge.enrichment_provider_cooldown
    ADD COLUMN http_status integer CHECK (http_status BETWEEN 100 AND 599);
