using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.CorporateMandateProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class CorporateMandateRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

    internal Task DisableJitAsync() => db.ExecuteAsync(Command("SET LOCAL jit = off"));
    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<Admission> AdmissionAsync(Guid admission, Guid? previous) =>
        db.QuerySingleAsync<Admission>(Command("""
            SELECT EXISTS (
                SELECT FROM ingestion.position_observation
                WHERE position_kind = 'management' AND batch_id IN (@admission, @previous::uuid)
            ) AS "HasManagement",
                (SELECT b.publication_scope FROM ingestion.bodacc_mandate_check m
                 JOIN ingestion.batch b ON b.id = m.batch_id WHERE m.batch_id = @admission) AS "PositionKey"
            """, new { admission, previous }));

    internal Task<bool> HasBindingsAsync(string[] numbers) => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (SELECT FROM ingestion.bodacc_mandate_check WHERE siren = ANY(@numbers) AND outcome = 'confirmed')
            OR EXISTS (SELECT FROM knowledge.corporate_mandate_organization WHERE siren = ANY(@numbers))
        """, new { numbers }));

    internal async Task<string[]> CheckedNumbersAsync(string? positionKey) => (await db.QueryAsync<string>(Command("""
        SELECT DISTINCT check_row.siren FROM ingestion.bodacc_mandate_check check_row
        JOIN ingestion.batch b ON b.id = check_row.batch_id
        WHERE check_row.siren IS NOT NULL AND (@positionKey::text IS NULL OR b.publication_scope = @positionKey)
        ORDER BY check_row.siren
        """, new { positionKey }))).ToArray();

    internal async Task<Organization[]> CurrentOrganizationsAsync(string? positionKey, string[]? numbers) =>
        (await db.QueryAsync<Organization>(Command("""
            WITH mandates AS MATERIALIZED (
                SELECT position_observation_id, position_key, batch_id, siren FROM read_model.bodacc_mandate
                WHERE (@positionKey::text IS NULL OR position_key = @positionKey)
                    AND (@numbers::text[] IS NULL OR siren = ANY(@numbers))
            )
            SELECT mandate.position_observation_id AS "PositionObservationId", mandate.position_key AS "PositionKey",
                mandate.batch_id AS "MandateBatchId", mandate.siren AS "Siren",
                unit.entity_id AS "LegalUnitId", unit.observation_id AS "LegalUnitObservationId"
            FROM mandates mandate
            CROSS JOIN LATERAL (
                SELECT entity_id, observation_id FROM knowledge.verified_unit
                WHERE siren = mandate.siren OFFSET 0
            ) unit
            """, new { positionKey, numbers }))).ToArray();

    internal async Task<Organization[]> StoredOrganizationsAsync(string? positionKey, string[]? numbers) =>
        (await db.QueryAsync<Organization>(Command("""
            SELECT position_observation_id AS "PositionObservationId", position_key AS "PositionKey",
                mandate_batch_id AS "MandateBatchId", siren AS "Siren",
                legal_unit_id AS "LegalUnitId", legal_unit_observation_id AS "LegalUnitObservationId"
            FROM knowledge.corporate_mandate_organization
            WHERE (@positionKey::text IS NULL OR position_key = @positionKey)
                AND (@numbers::text[] IS NULL OR siren = ANY(@numbers))
            """, new { positionKey, numbers }))).ToArray();

    internal Task RemoveOrganizationsAsync(string[] keys) => db.ExecuteAsync(Command("""
        DELETE FROM knowledge.corporate_mandate_organization WHERE position_key = ANY(@keys)
        """, new { keys }));

    internal Task SaveOrganizationsAsync(Organization[] organizations) => db.ExecuteAsync(Command("""
        INSERT INTO knowledge.corporate_mandate_organization
            (position_observation_id, position_key, mandate_batch_id, siren, legal_unit_id, legal_unit_observation_id)
        SELECT * FROM unnest(@positions::bigint[], @keys::text[], @batches::uuid[], @sirens::text[], @units::uuid[], @proofs::bigint[])
        ON CONFLICT (position_key) DO UPDATE SET position_observation_id = EXCLUDED.position_observation_id,
            mandate_batch_id = EXCLUDED.mandate_batch_id, siren = EXCLUDED.siren,
            legal_unit_id = EXCLUDED.legal_unit_id, legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
        """, new
    {
        positions = organizations.Select(row => row.PositionObservationId).ToArray(),
        keys = organizations.Select(row => row.PositionKey).ToArray(),
        batches = organizations.Select(row => row.MandateBatchId).ToArray(),
        sirens = organizations.Select(row => row.Siren).ToArray(),
        units = organizations.Select(row => row.LegalUnitId).ToArray(),
        proofs = organizations.Select(row => row.LegalUnitObservationId).ToArray()
    }));

    internal Task<DateTime> NowAsync() => db.ExecuteScalarAsync<DateTime>(Command("SELECT statement_timestamp()"));

    internal Task<DateTime?> CooldownAsync() => db.QuerySingleOrDefaultAsync<DateTime?>(Command("""
        SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = 'bodacc'
        """));

    internal Task<IEnumerable<Eligible>> EligibleRequestsAsync() => db.QueryAsync<Eligible>(Command("""
        SELECT p.position_key AS "PositionKey", e.event_id AS "EventId", e.revision AS "Revision", p.request_hash AS "Fingerprint"
        FROM ingestion.bodacc_mandate_request p JOIN events.event_journal e ON e.import_id = p.batch_id
        """));

    internal Task InsertRequestsAsync(Eligible[] rows, DateTime now) => db.ExecuteAsync(Command("""
        INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, next_attempt_at,
            documentary_input, admission_event_id)
        SELECT 'bodacc', entry.key, entry.revision, 20, @now, decode(entry.fingerprint, 'hex'), entry.event_id
        FROM unnest(@keys::text[], @revisions::bigint[], @fingerprints::text[], @events::uuid[]) entry(key, revision, fingerprint, event_id)
        ORDER BY entry.key ON CONFLICT (kind, request_key) DO NOTHING
        """, new
    {
        keys = rows.Select(row => row.PositionKey).ToArray(),
        revisions = rows.Select(row => row.Revision).ToArray(),
        fingerprints = rows.Select(row => row.Fingerprint).ToArray(),
        events = rows.Select(row => row.EventId).ToArray(),
        now
    }));

    internal Task<IEnumerable<Request>> LockRequestsAsync() => db.QueryAsync<Request>(Command("""
        SELECT request_key AS "PositionKey", admission_event_id AS "EventId", input_revision AS "Revision",
            encode(documentary_input, 'hex') AS "Fingerprint", lease_token AS "LeaseToken", lease_expires_at AS "LeaseExpiresAt",
            attempts AS "Attempts", next_attempt_at AS "NextAttemptAt", outcome AS "Outcome"
        FROM knowledge.enrichment_request WHERE kind = 'bodacc' ORDER BY request_key FOR UPDATE
        """));

    internal Task RetireRequestsAsync(string[] keys) => db.ExecuteAsync(Command("""
        UPDATE knowledge.enrichment_request SET outcome = 'withdrawn', next_attempt_at = NULL,
            lease_token = NULL, lease_expires_at = NULL
        WHERE kind = 'bodacc' AND request_key = ANY(@keys)
        """, new { keys }));

    internal Task UpdateRequestsAsync(Renewal[] rows) => db.ExecuteAsync(Command("""
        UPDATE knowledge.enrichment_request AS stored SET input_revision = entry.revision,
            admission_event_id = entry.event_id, documentary_input = decode(entry.fingerprint, 'hex'),
            continuation = NULL, lease_token = entry.lease_token, lease_expires_at = entry.lease_expires,
            attempts = entry.attempts, next_attempt_at = entry.deadline, outcome = entry.outcome
        FROM unnest(@keys::text[], @revisions::bigint[], @events::uuid[], @fingerprints::text[], @leases::uuid[],
            @expires::timestamptz[], @attempts::integer[], @deadlines::timestamptz[], @outcomes::text[])
            entry(key, revision, event_id, fingerprint, lease_token, lease_expires, attempts, deadline, outcome)
        WHERE (stored.kind, stored.request_key) = ('bodacc', entry.key)
        """, new
    {
        keys = rows.Select(row => row.Input.PositionKey).ToArray(),
        revisions = rows.Select(row => row.Input.Revision).ToArray(),
        events = rows.Select(row => row.Input.EventId).ToArray(),
        fingerprints = rows.Select(row => row.Input.Fingerprint).ToArray(),
        leases = rows.Select(row => row.LeaseToken).ToArray(),
        expires = rows.Select(row => row.LeaseExpiresAt).ToArray(),
        attempts = rows.Select(row => row.Attempts).ToArray(),
        deadlines = rows.Select(row => row.NextAttemptAt).ToArray(),
        outcomes = rows.Select(row => row.Outcome).ToArray()
    }));
}
