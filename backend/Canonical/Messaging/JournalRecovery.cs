using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Messaging;

// Criteria are static SQL from the registered adapters, over batch b and document d.
internal sealed record JournalSource(string Source, string Criteria, object? Parameters = null, bool ExactReplay = false)
{
    internal void LogRecovery(ILogger logger, int count) =>
        logger.LogInformation("Reprise du journal {Source} {Count}", Source, count);

    internal async Task<int?> RecoverAsync(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token, Guid? batchId = null,
        ILogger? startupLog = null)
    {
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT true FROM ingestion.source WHERE key = @source AND EXISTS (
                SELECT FROM ingestion.batch b WHERE b.source = @source
                  AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = b.id)
            ) FOR NO KEY UPDATE
            """ + (startupLog is null ? "" : " NOWAIT"), new { Source }, tx, cancellationToken: token)))
            return 0;

        var args = new DynamicParameters(Parameters);
        args.AddDynamicParams(new { Source, ObservationSnapshot.ContractVersion, batchId });
        List<(Guid Id, long Revision)> missing;
        try
        {
            missing = (await db.QueryAsync<(Guid Id, long Revision)>(new CommandDefinition($"""
                SELECT b.id, b.revision
                FROM ingestion.batch b
                JOIN ingestion.document d ON d.id = b.document_id AND d.source = b.source
                WHERE b.source = @source AND b.contract_version = @ContractVersion
                  AND (b.id = @batchId OR @batchId IS NULL)
                  AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = b.id)
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
                  AND ({Criteria})
                ORDER BY b.revision
                """, args, tx, cancellationToken: token))).AsList();
        }
        // Only the adapter's selection can reject local data. Never mask a failed journal write.
        catch (PostgresException error) when (startupLog is not null &&
            (error.SqlState.StartsWith("22", StringComparison.Ordinal) || error.SqlState == PostgresErrorCodes.RaiseException))
        {
            token.ThrowIfCancellationRequested();
            startupLog.LogError("Données invalides à la reprise du journal {Source} ({SqlState})", Source, error.SqlState);
            return null;
        }
        foreach (var (id, revision) in missing)
            await PostgreSqlOutbox.RecordAsync(db, tx, ObservationBatchAccepted.Create(id, Source, revision), token);
        return missing.Count;
    }
}

internal sealed class JournalRecovery(NpgsqlDataSource dataSource, IEnumerable<JournalSource> sources, ILogger<JournalRecovery> logger)
    : BackgroundService
{
    internal Task<int> RecoverAsync(string source, CancellationToken token, bool importing = false)
    {
        var journal = sources.SingleOrDefault(item => item.Source == source);
        return journal is null || (importing && journal.ExactReplay)
            ? Task.FromResult(0)
            : RecoverAsync(journal, token);
    }

    private async Task<int> RecoverAsync(JournalSource journal, CancellationToken token, bool startup = false)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        if (await journal.RecoverAsync(db, tx, token, startupLog: startup ? logger : null) is not { } count)
            return 0;
        await tx.CommitAsync(token);
        journal.LogRecovery(logger, count);
        return count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pending = sources.ToList();
        var seconds = 2;
        while (pending.Count > 0)
        {
            foreach (var journal in pending.ToArray())
            {
                try
                {
                    await RecoverAsync(journal, stoppingToken, startup: true);
                    pending.Remove(journal);
                }
                catch (NpgsqlException error)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    var reason = error.SqlState ?? error.GetType().Name;
                    if (!error.IsTransient && error.SqlState is not (PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled))
                        throw new InvalidOperationException($"Échec de reprise du journal {journal.Source} ({reason})");

                    logger.LogWarning("Reprise du journal {Source} différée ({SqlState}), nouvel essai dans {DelaySeconds} s",
                        journal.Source, reason, seconds);
                }
            }

            if (pending.Count == 0)
                return;
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            seconds = Math.Min(60, seconds * 2);
        }
    }
}
