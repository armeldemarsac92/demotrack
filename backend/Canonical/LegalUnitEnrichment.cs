using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class LegalUnitEnrichment(NpgsqlDataSource dataSource, EntrepriseConnector connector,
    TimeProvider clock) : BackgroundService
{
    private readonly EnrichmentQueue queue = new(dataSource);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = await ProcessNextAsync(stoppingToken);
            if (outcome is null or "provider-error")
                await Task.Delay(TimeSpan.FromSeconds(outcome is null ? 1 : 5), clock, stoppingToken);
        }
    }

    internal async Task<string?> ProcessNextAsync(CancellationToken token)
    {
        var claim = await queue.ClaimAsync(EntrepriseConnector.Source, token, requireAdmission: true);
        if (claim is null)
            return null;

        var local = await ApplyAsync(claim, null, token);
        if (local is not null)
            return local;

        var started = clock.GetUtcNow();
        EntrepriseObservation result;
        try
        {
            result = await connector.ObserveAsync(claim.RequestKey, token)
                ?? new EntrepriseObservation(claim.RequestKey, "inconclusive");
        }
        catch (EntrepriseRetryAfterException limited)
        {
            var outcome = await RetryAsync(claim, "rate-limited", limited.Delay, token);
            // The cooldown applies to the whole register, not just this SIREN.
            await Task.Delay(limited.Delay, clock, token);
            return outcome;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
        {
            return await RetryAsync(claim, "provider-error", TimeSpan.FromMinutes(1), token);
        }
        return await ApplyAsync(claim, result, token, started);
    }

    private async Task<string> RetryAsync(EnrichmentClaim claim, string outcome, TimeSpan delay, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await EnrichmentQueue.FinishAsync(connection, null, claim, outcome, clock.GetUtcNow() + delay, true, token)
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
        const string support = """
            SELECT source FROM knowledge.organization_siren
            WHERE registry_identifiers @> ARRAY['siren:' || @siren]
              AND siren = @siren AND purpose IN ('registration', 'identity')
            """;
        var locked = (await connection.QueryAsync<string>(new CommandDefinition($"""
            SELECT key FROM ingestion.source WHERE key IN ({support}) ORDER BY key FOR SHARE
            """, new { siren }, transaction, cancellationToken: token))).ToArray();
        if (result?.Document is not null)
            await SnapshotStore.LockSourceAsync(connection, transaction, EntrepriseConnector.Source, token);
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

        var stock = await connection.QuerySingleAsync<(bool Attested, string? Outcome, DateTimeOffset? Until)>(
            new CommandDefinition($"""
                SELECT EXISTS ({support} AND source = ANY(@locked)), outcome, valid_until
                FROM (SELECT 1) AS request LEFT JOIN knowledge.legal_unit_stock(@siren) ON true
                """, new { siren, locked }, transaction, cancellationToken: token));
        var outcome = stock.Outcome;
        var next = stock.Until;
        if (!restrict && (!stock.Attested || !EntrepriseConnector.IsSiren(siren)))
        {
            outcome = "unattested";
            // A new sponsor may have committed between our source scan and the
            // queue lock. Reacquire its lock on a fresh claim before any I/O.
            next = await connection.QuerySingleAsync<bool>(new CommandDefinition(
                $"SELECT EXISTS ({support})", new { siren }, transaction, cancellationToken: token)) &&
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
                    return accepted.Outcome;
            }
            next = clock.GetUtcNow().AddDays(outcome == EntrepriseObservation.NoResult ? 90 : 30);
        }

        if (current && !await EnrichmentQueue.FinishAsync(connection, transaction, claim, outcome, next, false, token))
            return "superseded";
        await transaction.CommitAsync(token);
        return outcome;
    }
}
