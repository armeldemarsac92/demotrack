-- A withdrawal may expand to stable record keys, document keys or several
-- members. All projections must see the actual additions in this transaction.
ALTER TABLE ingestion.withdrawal ADD COLUMN changed_in xid8;
ALTER TABLE ingestion.withdrawal ALTER COLUMN changed_in SET DEFAULT pg_current_xact_id();
CREATE INDEX withdrawal_change ON ingestion.withdrawal (changed_in) WHERE changed_in IS NOT NULL;

INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
SELECT o.id, 'observation', o.source_record_id, false
FROM ingestion.organization_observation c JOIN ingestion.observation o ON o.id = c.observation_id
WHERE c.organization_kind = 'regional_council' AND o.source_record_id <> o.external_id AND o.source_record_id <> ''
ON CONFLICT DO NOTHING;
