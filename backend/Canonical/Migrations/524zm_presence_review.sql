-- Both the upgrade and the recurring review revisit active site decisions,
-- including those whose original observations are no longer available.
CREATE INDEX active_presence_decisions ON knowledge.identity_candidate (reference_id)
WHERE method = 'organization_presence' AND state <> 'superseded';
