using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class RegistryFollowup(NpgsqlDataSource dataSource, ILogger<RegistryFollowup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (await RunNextAsync(dataSource, logger, token))
                    continue;
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                logger.LogError("Suivi du registre interrompu ({ExceptionType})", exception.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    internal static async Task<bool> RetryAsync(NpgsqlDataSource dataSource, string kind, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.registry_followup AS job
            SET attempts = 0, next_attempt_at = statement_timestamp(), failed_at = NULL
            FROM knowledge.current_registry_event AS active
            WHERE job.kind = @kind AND job.event_id = active.event_id AND job.failed_at IS NOT NULL
            """, new { kind }, cancellationToken: token)) > 0;
    }

    internal static async Task<bool> RunNextAsync(NpgsqlDataSource dataSource, ILogger logger, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object? args = null) =>
            new(sql, args, transaction, cancellationToken: token);

        var job = await connection.QuerySingleOrDefaultAsync<Pending>(Command("""
            SELECT job.kind, job.event_id AS "EventId", active.import_id AS "Batch", active.source AS "Source"
            FROM knowledge.registry_followup AS job
            JOIN knowledge.current_registry_event AS active USING (event_id)
            WHERE job.failed_at IS NULL AND job.next_attempt_at <= statement_timestamp()
            ORDER BY job.kind DESC, job.next_attempt_at, job.event_id LIMIT 1 FOR UPDATE OF job SKIP LOCKED
            """));
        if (job is null || !await connection.ExecuteScalarAsync<bool>(Command(IdentityOperations.TryResolutionLock)))
            return false;

        const string work = "registry_followup";
        await transaction.SaveAsync(work, token);
        try
        {
            if (job.Kind == "directory")
            {
                await new LegalUnitRequestRepository(connection, transaction, token).RequestAsync(admitted: job.Batch);
                await new LobbyingClientRelations(connection, transaction, token).RefreshAsync();
            }
            else if (!await connection.ExecuteScalarAsync<bool>(Command(
                "SELECT knowledge.recheck_registry_careers(@Batch)", job)) ||
                !await connection.ExecuteScalarAsync<bool>(Command("SELECT knowledge.project_registry_careers()")) ||
                !await connection.ExecuteScalarAsync<bool>(Command(
                    "SELECT knowledge.request_registry_employers(@Batch, @EventId)", job)))
                return false;

            // Acceptance can advance during a recheck. Take the source lock only for settlement.
            if (!await connection.ExecuteScalarAsync<bool>(Command(
                    "SELECT true FROM ingestion.source WHERE key = @Source FOR SHARE SKIP LOCKED", job)) ||
                await connection.ExecuteAsync(Command("""
                    DELETE FROM knowledge.registry_followup AS job USING knowledge.current_registry_event AS active
                    WHERE job.kind = @Kind AND job.event_id = @EventId AND job.event_id = active.event_id
                    """, job)) != 1)
                return false;

            // The final read must observe settlement of this job. A failure
            // rolls back its deletion and the preceding changes together.
            if (job.Kind == "careers")
            {
                var change = ProjectionChange.Publication(job.Batch);
                await IdentityProjection.RecheckDocumentaryLinksAsync(connection, transaction, change, "deferred_recheck", token);
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            await transaction.RollbackAsync(work, token);
            var attempt = await connection.ExecuteScalarAsync<int>(Command("""
                UPDATE knowledge.registry_followup AS job
                SET attempts = attempts + 1,
                    next_attempt_at = CASE attempts WHEN 0 THEN statement_timestamp() + interval '1 minute'
                        WHEN 1 THEN statement_timestamp() + interval '5 minutes' ELSE next_attempt_at END,
                    failed_at = CASE WHEN attempts = 2 THEN statement_timestamp() END
                FROM knowledge.current_registry_event AS active
                WHERE job.kind = @Kind AND job.event_id = @EventId AND job.event_id = active.event_id
                RETURNING job.attempts
                """, job));
            logger.LogWarning("Échec du suivi {Kind} du registre, tentative {Attempt}/3 ({Failure})",
                job.Kind, attempt, error is PostgresException pg ? pg.SqlState : error.GetType().Name);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    private sealed record Pending(string Kind, Guid EventId, Guid Batch, string Source);
}
