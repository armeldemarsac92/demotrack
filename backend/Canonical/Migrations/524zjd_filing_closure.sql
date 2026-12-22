-- Historical receipts keep their original keys and locators. A closure can
-- only be supplied by reading the native edition again.
ALTER TABLE ingestion.filing_edition
    ADD COLUMN closing_date date,
    ADD COLUMN closing_precision text,
    ADD COLUMN closing_raw text,
    ADD COLUMN closing_locator text,
    ADD COLUMN deposit_type text;
