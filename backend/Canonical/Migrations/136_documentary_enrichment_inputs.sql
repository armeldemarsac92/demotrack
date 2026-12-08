ALTER TABLE knowledge.enrichment_request
    ADD COLUMN documentary_input bytea,
    ADD COLUMN documentary_generation bigint NOT NULL DEFAULT 0;

CREATE INDEX enrichment_documentary_input_idx ON knowledge.enrichment_request (kind, request_key)
    WHERE documentary_input IS NOT NULL;
