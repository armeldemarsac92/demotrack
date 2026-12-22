DROP TRIGGER IF EXISTS recheck_corporate_projection ON events.consumer_receipts;
DROP TRIGGER IF EXISTS recheck_corporate_withdrawal ON ingestion.withdrawal;
DROP FUNCTION IF EXISTS knowledge.recheck_corporate_proofs();
DROP FUNCTION IF EXISTS knowledge.request_bodacc_mandates();
DROP FUNCTION IF EXISTS knowledge.refresh_corporate_mandate_organizations(text, text);
DROP FUNCTION IF EXISTS knowledge.request_legal_units(uuid, text, text[]);
DROP FUNCTION IF EXISTS knowledge.legal_unit_stock(text);
