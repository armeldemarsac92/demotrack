-- Leave earlier transitions unattributed. The projector sets its context
-- before resolving identities and commits the transitions with its receipt.
ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN source_event_id uuid REFERENCES events.event_journal (event_id),
    ADD COLUMN origin text CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck',
        'rebuild_repair', 'identity_exclusion'
    ));

ALTER TABLE knowledge.identity_resolution_transition
    ALTER COLUMN source_event_id SET DEFAULT nullif(current_setting('demotrack.projection_event_id', true), '')::uuid,
    ALTER COLUMN origin SET DEFAULT coalesce(
        nullif(current_setting('demotrack.fact_origin', true), ''),
        CASE WHEN nullif(current_setting('demotrack.withdrawal_source', true), '') IS NOT NULL THEN 'withdrawal' END
    );

-- A newer observation or rule version can renew proof for an existing pair.
-- Attribute the pair to its first recorded confirmation, including legacy ones.
CREATE VIEW knowledge.identity_first_confirmation AS
WITH first_confirmation AS (
    SELECT DISTINCT ON (transition.method, candidate.claimant_id, candidate.subject_id)
        transition.id AS transition_id, transition.method, transition.rule_version,
        candidate.claimant_id, candidate.subject_id,
        transition.claim_observation_id, transition.decision_observation_id,
        transition.occurred_at, transition.origin, transition.source_event_id
    FROM knowledge.identity_resolution_transition AS transition
    JOIN knowledge.identity_candidate AS candidate
        USING (method, rule_version, claim_observation_id, decision_observation_id)
    WHERE transition.current_state = 'confirmed'
    ORDER BY transition.method, candidate.claimant_id, candidate.subject_id, transition.id
)
SELECT confirmation.*,
       event.source AS triggering_source,
       event.revision AS triggering_revision,
       introduction.execution_origin AS triggering_batch_origin
FROM first_confirmation AS confirmation
LEFT JOIN events.event_journal AS event
    ON event.event_id = confirmation.source_event_id AND event.event_type = 'observation_batch_accepted'
LEFT JOIN ingestion.batch_origin AS introduction
    ON introduction.batch_id = event.import_id AND introduction.introduced
   AND confirmation.origin = 'observation_batch';
