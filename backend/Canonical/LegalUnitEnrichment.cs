using System.Data;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class LegalUnitEnrichment(NpgsqlDataSource dataSource, EntrepriseConnector connector,
    TimeProvider clock, IConfiguration? configuration = null) : BackgroundService
{
    private const int BatchSize = 96;
    private readonly EnrichmentQueue queue = new(dataSource);
    private DateTimeOffset nextNames;

    private const string ActiveSupport = """
        FROM knowledge.directory_sponsor
        WHERE registry_identifiers @> ARRAY['siren:' || @siren] AND siren = @siren
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = Math.Clamp(configuration?.GetValue("Sync:EmployerCandidateBatchSize", BatchSize) ?? BatchSize, 1, BatchSize);
        var batches = Math.Clamp(configuration?.GetValue("Sync:EmployerCandidateBatchesPerRun", 2) ?? 2, 1, 4);
        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = await ProcessNextAsync(stoppingToken);
            if (outcome is null && clock.GetUtcNow() >= nextNames &&
                await QueueEmployerNamesAsync(batch * batches, stoppingToken) > 0)
                continue;
            if (outcome is null || LegalUnitRequestRepository.TemporaryFailures.Contains(outcome))
                await Task.Delay(TimeSpan.FromSeconds(outcome is null ? 1 : 5), clock, stoppingToken);
        }
    }

    internal async Task<int> QueueEmployerNamesAsync(int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var (queued, remaining) = await new EmployerNameSchedule(connection, token).QueueAsync(limit);
        Telemetry.EmployerBacklog.Record(remaining);
        var minutes = Math.Clamp(configuration?.GetValue("Sync:EmployerCandidateContinuationMinutes", 60) ?? 60, 1, 1440);
        nextNames = clock.GetUtcNow().AddMinutes(remaining > 0 || queued > 0 ? minutes : 1440);
        return queued;
    }

    private async Task<string> SearchEmployerAsync(EnrichmentClaim claim, CancellationToken token)
    {
        (string Name, Array Positions, bool Local, int Page) input;
        await using (var db = await dataSource.OpenConnectionAsync(token))
            input = await db.QuerySingleOrDefaultAsync<(string, Array, bool, int)>(new CommandDefinition("""
                SELECT i.label, i.positions, cardinality(i.local_sirens) > 0,
                       CASE WHEN h.provider_coverage = 'more' AND h.positions = i.positions AND h.proofs = i.proofs
                            THEN jsonb_array_length(h.provider_pages) + 1 ELSE 1 END
                FROM knowledge.current_employer(@RequestKey) AS i
                LEFT JOIN knowledge.employer_search AS h ON h.request_key = @RequestKey
                """, new { claim.RequestKey }, cancellationToken: token));

        CorporateCandidates? result = null;
        if (input.Name is not null && !input.Local)
            result = await connector.FindCorporateCandidatesAsync(input.Name, token, input.Page);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // Acceptance and withdrawal take a conflicting lock on the same sources.
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT key FROM ingestion.source WHERE key IN
                ('hatvp', 'biographies', 'ecologie-biographies', 'bercy-biographies', 'lobbying', 'entreprises', 'dila')
            ORDER BY key FOR SHARE
            """, transaction: transaction, cancellationToken: token));
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return "superseded";
        var outcome = input.Name is null ? "superseded" :
            await connection.ExecuteScalarAsync<string>(new CommandDefinition(
                """
                SELECT knowledge.record_employer_search(@RequestKey, @Positions::bigint[], @sirens::text[],
                    @page, @total, @received, @sha256)
                """, new
                {
                    claim.RequestKey,
                    input.Positions,
                    sirens = result?.Sirens,
                    page = result is null ? (int?)null : input.Page,
                    total = result?.Total,
                    received = result?.Received,
                    sha256 = result?.Sha256
                }, transaction, cancellationToken: token)) ?? "superseded";
        if (!await EnrichmentQueue.FinishAsync(connection, transaction, claim, outcome, null, false, token))
            return "superseded";
        await transaction.CommitAsync(token);
        Telemetry.EmployerSearches.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        return outcome;
    }

    internal async Task<string> ImportAsync(string siren, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(siren))
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));

        await AdmitAsync(siren, token);
        var outcome = await ProcessNextAsync(token, siren);
        if (outcome is not null)
            return outcome;

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var status = await connection.QuerySingleAsync<(bool Attested, string? Outcome, DateTime? NextAttempt,
            DateTime? BlockedUntil, DateTime At)>(new CommandDefinition($"""
            SELECT EXISTS (SELECT {ActiveSupport}), request.outcome, request.next_attempt_at,
                (SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = @kind), statement_timestamp()
            FROM (SELECT 1) AS target
            LEFT JOIN knowledge.enrichment_request AS request ON (request.kind, request.request_key) = (@kind, @siren)
            """, new { kind = EntrepriseConnector.Source, siren }, transaction, cancellationToken: token));
        if (!status.Attested)
            return "unattested";
        var stock = await new LegalUnitRequestRepository(connection, transaction, token).ReadStockAsync(siren, status.At);
        if (stock is not null)
            return stock.Outcome;
        if (status.Outcome == "withdrawn" || (status.Outcome == "no-result" && status.NextAttempt > status.At))
            return status.Outcome;
        return status.BlockedUntil > status.At ? "rate-limited" : "deferred";
    }

    private async Task AdmitAsync(string siren, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if ((await LockSponsorsAsync(connection, transaction, siren, token)).Length != 0)
            await new LegalUnitRequestRepository(connection, transaction, token).RequestAsync(target: siren);
        await transaction.CommitAsync(token);
    }

    internal async Task<string?> ProcessNextAsync(CancellationToken token)
    {
        await queue.RecoverExpiredAsync(EntrepriseConnector.Source, BatchSize, LegalUnitRequestRepository.RetryHours,
            "SELECT 1 WHERE r.admission_event_id IS NOT NULL", token, LegalUnitRequestRepository.TemporaryFailures);
        return await ProcessNextAsync(token, null);
    }

    private async Task<string?> ProcessNextAsync(CancellationToken token, string? siren)
    {
        var claim = await queue.ClaimAsync(EntrepriseConnector.Source, token, requestKey: siren,
            requireAdmission: true, archivedOnly: false);
        if (claim is null)
            return null;

        var started = clock.GetUtcNow();
        EntrepriseObservation? result;
        try
        {
            if (claim.RequestKey.StartsWith("name:", StringComparison.Ordinal))
                return await SearchEmployerAsync(claim, token);

            var local = await ApplyAsync(claim, null, token);
            if (local is not null)
                return local;
            result = await connector.ObserveAsync(claim.RequestKey, token);
        }
        catch (EntrepriseRetryAfterException limited)
        {
            return await RetryAsync(claim, "rate-limited", limited.Delay, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
        {
            return await RetryAsync(claim, "provider-error", TimeSpan.FromMinutes(1), token);
        }
        if (result is null)
            return await RetryAsync(claim, "inconclusive", TimeSpan.FromMinutes(1), token);

        return await ApplyAsync(claim, result, token, started);
    }

    private static async Task<string[]> LockSponsorsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string siren, CancellationToken token) => (await connection.QueryAsync<string>(new CommandDefinition($"""
            SELECT key FROM ingestion.source WHERE key IN (SELECT source {ActiveSupport}) ORDER BY key FOR SHARE
            """, new { siren }, transaction, cancellationToken: token))).ToArray();

    private async Task<string> RetryAsync(EnrichmentClaim claim, string outcome, TimeSpan delay, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var now = clock.GetUtcNow();
        return await EnrichmentQueue.FinishAsync(connection, null, claim, outcome, now + delay, true, token,
            nextCycle: now.AddHours(LegalUnitRequestRepository.RetryHours))
            ? outcome : "superseded";
    }

    // No transaction spans the HTTP request. Recheck the live sponsors, lease
    // and stock after I/O, under the same source locks as acceptance and withdrawal.
    private async Task<string?> ApplyAsync(EnrichmentClaim claim, EntrepriseObservation? result, CancellationToken token,
        DateTimeOffset? started = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var siren = claim.RequestKey;
        var locked = await LockSponsorsAsync(connection, transaction, siren, token);
        if (result?.Document is not null)
        {
            await SnapshotStore.LockSourceAsync(connection, transaction, EntrepriseConnector.Source, token);
            // Publication and withdrawal lock the affected identities before
            // updating a lease. Admission must follow that same order.
            await connection.ExecuteAsync(new CommandDefinition(IdentityOperations.ResolutionLock,
                transaction: transaction, cancellationToken: token));
        }
        var current = await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token);
        // An official restriction still protects a previously public entry after
        // the last sponsor disappeared. Never supersede a newer register edition.
        var restrict = result?.Outcome is EntrepriseObservation.Restricted or EntrepriseObservation.OutsideScope &&
            await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM ingestion.source_scope AS registry
                    JOIN ingestion.batch AS batch USING (source, revision)
                    JOIN ingestion.legal_unit_observation AS unit ON unit.batch_id = batch.id
                    JOIN ingestion.document AS doc ON doc.id = batch.document_id
                    WHERE registry.source = @provider AND registry.scope = @siren
                      AND unit.outcome = 'checked' AND doc.collected_at <= @started)
                """, new { provider = EntrepriseConnector.Source, siren, started }, transaction, cancellationToken: token));
        if (!current && !restrict)
            return "superseded";

        var attested = await connection.QuerySingleAsync<bool>(new CommandDefinition($"""
            SELECT EXISTS (SELECT {ActiveSupport} AND source = ANY(@locked))
            """, new { siren, locked }, transaction, cancellationToken: token));
        var stock = await new LegalUnitRequestRepository(connection, transaction, token).ReadStockAsync(siren);
        var outcome = stock?.Outcome;
        DateTimeOffset? next = stock?.ValidUntil;
        if (!restrict && (!attested || !EntrepriseConnector.IsSiren(siren)))
        {
            outcome = "unattested";
            // A new sponsor may have committed between our source scan and the
            // queue lock. Reacquire its lock on a fresh claim before any I/O.
            next = await connection.QuerySingleAsync<bool>(new CommandDefinition(
                $"SELECT EXISTS (SELECT {ActiveSupport})", new { siren }, transaction, cancellationToken: token)) &&
                EntrepriseConnector.IsSiren(siren) ? clock.GetUtcNow() : null;
        }
        else if (outcome is null || (restrict && outcome != "withdrawn"))
        {
            if (result is null)
                return null;
            outcome = result.Outcome;
            if (result.Document is not null)
            {
                var accepted = await LegalUnitObservation.AcceptAsync(connection, transaction, result, token);
                if (accepted.Outcome is not ("accepted" or "unchanged"))
                {
                    // Acceptance can have staged a partial edition before detecting a withdrawal.
                    await transaction.RollbackAsync(token);
                    if (current && !await EnrichmentQueue.FinishAsync(connection, null, claim, accepted.Outcome, null, false, token))
                        return "superseded";
                    return accepted.Outcome;
                }
            }
            next = clock.GetUtcNow().AddDays(outcome == EntrepriseObservation.NoResult ? 90 : 30);
        }

        if (current && !await EnrichmentQueue.FinishAsync(connection, transaction, claim, outcome, next, false, token))
            return "superseded";
        await transaction.CommitAsync(token);
        return outcome;
    }
}
