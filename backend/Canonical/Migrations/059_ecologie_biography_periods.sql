CREATE TABLE ingestion.ecologie_biography_period (
    group_key text NOT NULL,
    term_key text NOT NULL,
    starts_at text NOT NULL,
    ends_at text NOT NULL,
    alias_keys text[] NOT NULL,
    PRIMARY KEY (group_key, term_key, starts_at, ends_at)
);

INSERT INTO ingestion.ecologie_biography_period (group_key, term_key, starts_at, ends_at, alias_keys)
SELECT membership.group_key, coalesce(membership.member_key, proof.external_id),
       coalesce(position.effective_from_raw, ''), coalesce(position.effective_to_raw, ''),
       array_agg(DISTINCT proof.external_id) || coalesce(
           array_agg(DISTINCT alias.external_id) FILTER (WHERE alias.external_id IS NOT NULL), '{}')
FROM ingestion.batch AS batch
JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
JOIN ingestion.position_observation AS position ON position.observation_id = proof.id
JOIN ingestion.observation_exclusion_group AS membership ON membership.observation_id = proof.id
LEFT JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = proof.id AND alias.scope = 'observation'
    AND starts_with(alias.external_id, 'biographies:position:')
WHERE batch.source = 'ecologie-biographies'
GROUP BY membership.group_key, coalesce(membership.member_key, proof.external_id),
         coalesce(position.effective_from_raw, ''), coalesce(position.effective_to_raw, '');
