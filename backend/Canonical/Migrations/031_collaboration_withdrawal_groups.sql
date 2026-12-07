ALTER TABLE ingestion.observation_exclusion_group ADD COLUMN member_key text CHECK (member_key <> '');

UPDATE ingestion.observation_exclusion_group AS role
SET member_key = alias.external_id
FROM ingestion.observation_withdrawal_key AS alias
WHERE alias.observation_id = role.observation_id AND alias.scope = 'observation' AND alias.carry_forward
  AND starts_with(role.group_key, 'assemblee:collaborations:')
  AND starts_with(alias.external_id, 'assemblee:collaboration-withdrawal:');

INSERT INTO ingestion.observation_exclusion_group (observation_id, group_key, member_key)
SELECT DISTINCT person.observation_id, role.group_key, role.member_key
FROM ingestion.observation_exclusion_group AS role
JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
WHERE starts_with(role.group_key, 'assemblee:collaborations:') AND role.member_key IS NOT NULL
ON CONFLICT DO NOTHING;

UPDATE ingestion.withdrawal_group AS guard
SET retained_keys = ARRAY (
    SELECT DISTINCT coalesce(member.member_key, previous.key)
    FROM unnest(guard.retained_keys) AS previous(key)
    LEFT JOIN LATERAL (
        SELECT entry.member_key
        FROM ingestion.observation_exclusion_group AS entry
        JOIN ingestion.observation AS observation ON observation.id = entry.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
        WHERE entry.group_key = guard.group_key AND entry.member_key IS NOT NULL
          AND batch.source = guard.source AND observation.external_id = previous.key
        LIMIT 1
    ) AS member ON true
)
WHERE guard.source = 'assemblee' AND starts_with(guard.group_key, 'assemblee:collaborations:');

CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT observation.*
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE observation.visibility = 'public'
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (observation.external_id, observation.source_record_id)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = observation.id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_exclusion_group AS exclusion
    JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
        AND withdrawn.group_key = exclusion.group_key
    WHERE exclusion.observation_id = observation.id
      AND NOT (coalesce(exclusion.member_key, observation.external_id) = ANY (withdrawn.retained_keys))
  );
