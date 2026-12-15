-- A name is a private lead. Reuse the enterprise queue, cooldown and leases.
CREATE FUNCTION knowledge.employer_key(label text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT 'name:' || encode(sha256(convert_to(lower(btrim(label)), 'UTF8')), 'hex');
$$;

CREATE INDEX employer_label ON ingestion.organization_observation(knowledge.employer_key(display_name))
    WHERE organization_kind IN ('declared_organization', 'documented_organization', 'registered_interest_organization', 'legal_unit');
CREATE INDEX employer_usage ON ingestion.organization_observation(knowledge.employer_key(usage_name))
    WHERE organization_kind = 'registered_interest_organization';

CREATE VIEW knowledge.employer_mention AS
SELECT knowledge.employer_key(o.display_name) AS request_key, btrim(o.display_name) AS label,
       job.observation_id, o.observation_id AS organization_proof, job.person_id, job.document_id, journal.event_id
FROM ingestion.organization_observation AS o
JOIN read_model.projected_identity AS firm ON firm.observation_id = o.observation_id
JOIN read_model.projected_position AS job ON job.organization_id = firm.entity_id
JOIN ingestion.position_observation AS role ON role.observation_id = job.observation_id AND role.batch_id = o.batch_id
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation WHERE id = job.observation_id LIMIT 1
) AS proof
JOIN events.event_journal AS journal ON journal.import_id = role.batch_id
WHERE o.organization_kind IN ('declared_organization', 'documented_organization')
  AND cardinality(o.registry_identifiers) = 0 AND o.invalid_siret IS NOT TRUE
  AND length(btrim(o.display_name)) BETWEEN 3 AND 180
  AND ((job.source = 'hatvp' AND o.sector = 'unknown' AND role.position_kind IN ('professional','consulting','management'))
       OR (job.source IN ('biographies','ecologie-biographies','bercy-biographies') AND o.sector = 'private'))
  AND NOT EXISTS (SELECT FROM knowledge.superseded_edition stale
                  WHERE (stale.source, stale.revision) = (job.source, job.revision));

-- A restriction outlives the refresh interval of the register.
CREATE VIEW knowledge.unavailable_employer AS
SELECT unit.siren FROM ingestion.source_scope current
JOIN ingestion.batch batch ON (batch.source, batch.publication_scope, batch.revision) =
                              (current.source, current.scope, current.revision)
JOIN ingestion.legal_unit_observation unit ON unit.batch_id = batch.id
WHERE current.source = 'entreprises' AND (unit.outcome <> 'checked'
    OR EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
    OR EXISTS (
        SELECT FROM ingestion.observation AS observed
        JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
        JOIN ingestion.withdrawal AS retired ON retired.source = current.source
            AND (retired.scope, retired.external_id) = (alias.scope, alias.external_id)
        WHERE observed.batch_id = batch.id))
UNION
SELECT right(external_id, 9) FROM ingestion.withdrawal
WHERE source = 'entreprises' AND ((scope = 'observation' AND external_id ~ '^entreprises:siren:[0-9]{9}$')
                              OR (scope = 'document' AND external_id ~ '^annuaire:siren:[0-9]{9}$'));

CREATE VIEW knowledge.employer_reference AS
SELECT name.request_key, reference.observation_id, reference.siren
FROM (
    SELECT knowledge.employer_key(display_name) AS request_key, observation_id, original_type
    FROM ingestion.organization_observation WHERE organization_kind = 'registered_interest_organization'
    UNION ALL
    SELECT knowledge.employer_key(usage_name), observation_id, original_type
    FROM ingestion.organization_observation
    WHERE organization_kind = 'registered_interest_organization' AND usage_name IS NOT NULL
) AS name
CROSS JOIN LATERAL (
    SELECT siren, observation_id FROM knowledge.organization_siren
    WHERE observation_id = name.observation_id AND purpose = 'identity' LIMIT 1
) AS reference
WHERE lower(normalize(coalesce(name.original_type, ''))) NOT IN
      ('travailleur indépendant', 'consultant indépendant', 'avocat indépendant')
UNION ALL
SELECT knowledge.employer_key(o.display_name), unit.observation_id, unit.siren
FROM ingestion.organization_observation AS o
CROSS JOIN LATERAL (
    SELECT siren, observation_id FROM read_model.verified_legal_unit_registration
    WHERE siren = substr(o.registry_identifiers[1], 7) AND observation_id = o.observation_id LIMIT 1
) AS unit
WHERE o.organization_kind = 'legal_unit';

CREATE VIEW knowledge.employer_input AS
SELECT mention.*, coalesce(ref.proofs, '{}') AS proofs, coalesce(ref.sirens, '{}') AS local_sirens,
       sha256(convert_to(jsonb_build_array(mention.positions, ref.proofs)::text, 'UTF8')) AS fingerprint
FROM (
    SELECT request_key, array_agg(DISTINCT observation_id ORDER BY observation_id) AS positions,
           max(document_id) AS revision, (array_agg(event_id ORDER BY document_id DESC))[1] AS event_id,
           count(DISTINCT organization_proof) AS mentions, count(DISTINCT person.claimant_id) > 1 AS shared
    FROM knowledge.employer_mention
    LEFT JOIN knowledge.identity_candidate AS person ON person.subject_id = person_id
        AND person.method IN ('exact_hatvp_parliament_declaration', 'government_appointment') AND person.state = 'confirmed'
    GROUP BY request_key
) AS mention
LEFT JOIN (
    SELECT request_key, array_agg(DISTINCT observation_id ORDER BY observation_id) AS proofs,
           array_agg(DISTINCT siren ORDER BY siren) AS sirens
    FROM knowledge.employer_reference
    WHERE siren NOT IN (SELECT siren FROM knowledge.unavailable_employer)
    GROUP BY request_key
) AS ref USING (request_key);

CREATE TABLE knowledge.employer_search (
    request_key text PRIMARY KEY,
    positions bigint[] NOT NULL,
    proofs bigint[] NOT NULL,
    provider_sirens text[] NOT NULL DEFAULT '{}',
    provider_checked_at timestamptz,
    sirens text[] NOT NULL,
    checked_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    empty_attempts int NOT NULL,
    status text GENERATED ALWAYS AS (CASE cardinality(sirens)
        WHEN 0 THEN 'no-match' WHEN 1 THEN 'awaiting-evidence' ELSE 'ambiguous' END) STORED,
    reason text GENERATED ALWAYS AS (CASE cardinality(sirens)
        WHEN 0 THEN 'no-diffusible-candidate' WHEN 1 THEN 'missing-documentary-proof'
        ELSE 'multiple-unproven-candidates' END) STORED
);

CREATE FUNCTION knowledge.queue_employer_names(batch_size int)
RETURNS TABLE(queued int, remaining int) LANGUAGE sql SET jit = off AS $$
    WITH due AS MATERIALIZED (
        SELECT i.request_key, i.event_id, i.revision, i.fingerprint,
               row_number() OVER (ORDER BY q.request_key IS NOT NULL DESC, s.checked_at,
                   (cardinality(i.local_sirens) > 0) DESC, i.shared DESC, i.mentions DESC, i.request_key) AS rank
        FROM knowledge.employer_input AS i
        LEFT JOIN knowledge.employer_search AS s USING (request_key)
        LEFT JOIN knowledge.enrichment_request AS q ON q.kind = 'entreprises' AND q.request_key = i.request_key
        WHERE q.lease_expires_at <= statement_timestamp()
           OR (q.next_attempt_at IS NULL AND (q.documentary_input IS DISTINCT FROM i.fingerprint
            OR (q.outcome = 'rate-limited' AND NOT EXISTS (
                SELECT FROM knowledge.enrichment_provider_cooldown
                WHERE provider = 'entreprises' AND blocked_until > statement_timestamp()))
            OR (s.empty_attempts BETWEEN 1 AND 2 AND s.checked_at <= statement_timestamp() - interval '30 days'
                AND q.outcome = 'no-match')
            OR EXISTS (SELECT FROM unnest(s.provider_sirens) AS candidate
                       WHERE (candidate = ANY(s.sirens)) IS DISTINCT FROM
                             (candidate NOT IN (SELECT siren FROM knowledge.unavailable_employer))
                         AND q.outcome = s.status)))
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS q
            (kind, request_key, input_revision, admission_event_id, priority, documentary_input)
        SELECT 'entreprises', request_key, revision, event_id, -rank, fingerprint
        FROM due WHERE rank <= batch_size ORDER BY rank
        ON CONFLICT (kind, request_key) DO UPDATE
        SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
            documentary_input = EXCLUDED.documentary_input, outcome = NULL, next_attempt_at = statement_timestamp(),
            attempts = 0, lease_token = NULL, lease_expires_at = NULL
        WHERE q.next_attempt_at IS NULL OR q.lease_expires_at <= statement_timestamp()
        RETURNING 1
    )
    SELECT count(*)::int, (SELECT count(*)::int FROM due) - count(*)::int FROM admitted;
$$;

-- A projected position can cease to be public while a job is waiting or in flight.
-- Obtain the spelling from a live witness only. A changed set needs its own check.
CREATE FUNCTION knowledge.current_employer(target text)
RETURNS TABLE(label text, positions bigint[], proofs bigint[], local_sirens text[])
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT witness.label, witness.positions, i.proofs, i.local_sirens
    FROM knowledge.employer_input AS i
    JOIN knowledge.enrichment_request AS q ON q.kind = 'entreprises' AND q.request_key = i.request_key
        AND q.documentary_input = i.fingerprint AND q.admission_event_id = i.event_id
    CROSS JOIN LATERAL (
        SELECT min(m.label) AS label, array_agg(DISTINCT m.observation_id ORDER BY m.observation_id) AS positions
        FROM knowledge.employer_mention m
        CROSS JOIN LATERAL (SELECT FROM read_model.position WHERE observation_id = m.observation_id LIMIT 1) visible
        WHERE m.request_key = target AND m.observation_id = ANY(i.positions)
        HAVING count(*) > 0
    ) AS witness
    WHERE i.request_key = target;
$$;

CREATE FUNCTION knowledge.record_employer_search(target text, expected bigint[], candidates text[]) RETURNS text
LANGUAGE sql SET jit = off AS $$
    INSERT INTO knowledge.employer_search AS s
        (request_key, positions, proofs, provider_sirens, provider_checked_at, sirens, empty_attempts)
    SELECT target, i.positions, i.proofs, coalesce(candidates, previous.provider_sirens, '{}'),
           CASE WHEN candidates IS NULL THEN previous.provider_checked_at ELSE statement_timestamp() END,
           available.sirens,
           CASE WHEN cardinality(available.sirens) > 0 THEN 0
                WHEN i.positions = previous.positions THEN previous.empty_attempts + 1 ELSE 1 END
    FROM knowledge.current_employer(target) AS i
    LEFT JOIN knowledge.employer_search AS previous ON previous.request_key = target
    CROSS JOIN LATERAL (
        SELECT ARRAY(
            SELECT DISTINCT candidate FROM unnest(i.local_sirens || coalesce(candidates, previous.provider_sirens)) AS candidate
            WHERE candidate NOT IN (SELECT siren FROM knowledge.unavailable_employer)
            ORDER BY candidate
        ) AS sirens
    ) AS available
    WHERE i.positions = expected AND (candidates IS NOT NULL OR cardinality(i.local_sirens) > 0)
    ON CONFLICT (request_key) DO UPDATE
    SET positions = EXCLUDED.positions, proofs = EXCLUDED.proofs, provider_sirens = EXCLUDED.provider_sirens,
        provider_checked_at = EXCLUDED.provider_checked_at, sirens = EXCLUDED.sirens, checked_at = EXCLUDED.checked_at,
        empty_attempts = EXCLUDED.empty_attempts
    RETURNING status;
$$;
