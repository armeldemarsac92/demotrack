-- Older workers still read this flag during a rolling upgrade. A withdrawal
-- must not retire unrelated decisions while another edition awaits projection.
UPDATE knowledge.exact_identity_adapter
SET recheck_catalogue_on_withdrawal = false
WHERE recheck_catalogue_on_withdrawal;
