-- DOSLEG validates voter and delegator keys even when a prior withdrawal
-- prevented their inclusion in the first public register of senators.
CREATE OR REPLACE VIEW read_model.parliament_vote AS
SELECT vote.*
FROM ingestion.parliament_vote_observation AS vote
CROSS JOIN LATERAL (
    SELECT source, external_id FROM read_model.parliament_ballot
    WHERE observation_id = vote.ballot_id AND batch_id = vote.batch_id LIMIT 1
) AS ballot
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS w WHERE w.source = ballot.source AND w.scope = 'observation'
      AND w.external_id IN (vote.external_id,
          ballot.source || ':attribution:' || ballot.external_id || ':' || split_part(vote.actor_key, ':', 3))
)
AND NOT EXISTS (
    SELECT FROM (
        -- Match withdrawals once per statement, even for an actor with thousands of votes.
        WITH officials AS (
            SELECT * FROM (VALUES
                ('assemblee-votes', 'assemblee:person:', ARRAY['assemblee', 'assemblee-archives']),
                ('senat-votes', 'senat:person:', ARRAY['senat'])
            ) AS provider(source, prefix, registers)
        ), discarded AS MATERIALIZED (
            SELECT provider.source, provider.registers, b.id
            FROM officials AS provider
            JOIN ingestion.withdrawn_document AS discarded ON discarded.source = ANY(provider.registers)
            JOIN ingestion.batch AS b ON b.document_id = discarded.id
        ), removed AS MATERIALIZED (
            SELECT provider.source,
                   CASE WHEN starts_with(w.external_id, prefix) THEN w.external_id ELSE prefix || w.external_id END AS actor_key
            FROM officials AS provider
            JOIN ingestion.withdrawal AS w ON w.source = ANY(array_append(provider.registers, provider.source))
            WHERE w.scope = 'observation' AND (starts_with(w.external_id, prefix)
                OR (provider.source = 'assemblee-votes' AND w.external_id ~ '^PA[0-9]+$')
                OR (provider.source = 'senat-votes' AND w.external_id ~ '^[A-Za-z0-9]{6}$'))
            UNION
            SELECT provider.source, person.source_entity_id
            FROM discarded AS provider
            CROSS JOIN LATERAL (
                SELECT source_entity_id, observation_id FROM ingestion.person_observation WHERE batch_id = provider.id OFFSET 0
            ) AS person
            JOIN ingestion.observation AS proof ON proof.id = person.observation_id
            WHERE proof.visibility = 'public' AND proof.assertion_kind = 'official_record' AND NOT EXISTS (
                SELECT FROM knowledge.identity AS registered
                CROSS JOIN LATERAL (
                    SELECT FROM read_model.identity WHERE entity_id = registered.id LIMIT 1
                ) AS visible
                WHERE registered.source = ANY(provider.registers) AND registered.kind = 'person'
                  AND registered.source_entity_id = person.source_entity_id
            )
        )
        SELECT * FROM removed
    ) AS retired
    WHERE retired.source = ballot.source AND retired.actor_key IN (vote.actor_key, vote.delegator_key)
);
