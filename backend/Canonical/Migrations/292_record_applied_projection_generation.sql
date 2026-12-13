-- The outbox can advance independently of the delivery that wrote a receipt.
-- Leave earlier receipts and receipts for superseded editions unknown.
ALTER TABLE events.consumer_receipts
    ADD COLUMN applied_projection_generation bigint CHECK (applied_projection_generation >= 0);
