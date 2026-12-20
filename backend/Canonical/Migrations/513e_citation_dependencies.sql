-- The batch is part of the proof key. Index it here so an unrelated large
-- edition need not enumerate either its observations or the historic catalogue.
ALTER TABLE ingestion.named_act ADD COLUMN batch_id uuid;
UPDATE ingestion.named_act a SET batch_id = o.batch_id FROM ingestion.observation o WHERE o.id = a.observation_id;
ALTER TABLE ingestion.named_act ALTER COLUMN batch_id SET NOT NULL,
    ADD FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation(id, batch_id) ON DELETE CASCADE;
CREATE INDEX named_act_batch ON ingestion.named_act(batch_id);

ALTER TABLE ingestion.act_registration ADD COLUMN batch_id uuid;
UPDATE ingestion.act_registration r SET batch_id = o.batch_id FROM ingestion.observation o WHERE o.id = r.observation_id;
ALTER TABLE ingestion.act_registration ALTER COLUMN batch_id SET NOT NULL,
    ADD FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation(id, batch_id) ON DELETE CASCADE;
CREATE INDEX act_registration_batch ON ingestion.act_registration(batch_id);

INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
SELECT o.id, 'observation', o.source_record_id, false
FROM (SELECT observation_id FROM ingestion.named_act
      UNION ALL SELECT observation_id FROM ingestion.act_registration) input
JOIN ingestion.observation o ON o.id = input.observation_id
WHERE o.source_record_id <> o.external_id AND o.source_record_id <> ''
ON CONFLICT DO NOTHING;

-- Give the projection the changes to independent anchors made by its own
-- transaction, including rechecks in a savepoint. No dirty queue to drain.
ALTER TABLE knowledge.identity_candidate ADD COLUMN changed_in xid8;
ALTER TABLE knowledge.identity_candidate ALTER COLUMN changed_in SET DEFAULT pg_current_xact_id();

CREATE FUNCTION knowledge.mark_projection_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.changed_in := pg_current_xact_id();
    RETURN NEW;
END;
$$;

CREATE TRIGGER mark_identity_change BEFORE UPDATE ON knowledge.identity_candidate
    FOR EACH ROW EXECUTE FUNCTION knowledge.mark_projection_change();
CREATE INDEX identity_anchor_change ON knowledge.identity_candidate(changed_in)
    WHERE method <> 'named_document_citation' AND changed_in IS NOT NULL;

-- A private response may be the only key of the withdrawal. A later
-- edition of the same scope can still depend on that earlier admission.
ALTER TABLE knowledge.document_analysis_binding ADD COLUMN changed_in xid8;
CREATE TRIGGER mark_admission_withdrawal BEFORE UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS DISTINCT FROM NEW.withdrawn_at AND OLD.admitted_batch_id IS NOT NULL)
    EXECUTE FUNCTION knowledge.mark_projection_change();
CREATE INDEX withdrawn_analysis_admission ON knowledge.document_analysis_binding(changed_in)
    WHERE changed_in IS NOT NULL;

CREATE INDEX named_act_block ON ingestion.named_act(act_id, role, observation_id);
CREATE INDEX named_act_references ON ingestion.named_act USING gin(cited_acts)
    WITH (fastupdate = off) WHERE cardinality(cited_acts) > 0;

CREATE INDEX named_act_claim ON knowledge.identity_candidate(claimant_id, subject_id)
    WHERE state = 'confirmed';
CREATE INDEX named_act_subject ON knowledge.identity_candidate(subject_id, claimant_id)
    WHERE state = 'confirmed';
CREATE INDEX named_decision_pair ON knowledge.identity_candidate(decision_observation_id)
    WHERE method = 'named_document_citation' AND rule_version = 1;

-- An upgraded database also maintains public links on disk. A proof can
-- lose its rights without a change of identity. Refresh only those members.
CREATE FUNCTION knowledge.refresh_citation_members(affected bigint[]) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        PERFORM knowledge.refresh_identity_publication(ARRAY(
            SELECT DISTINCT subject_id FROM knowledge.identity_candidate
            WHERE method = 'named_document_citation' AND rule_version = 1
              AND (decision_observation_id = ANY(affected) OR claim_observation_id = ANY(affected))
        ));
    END IF;
END;
$$;
