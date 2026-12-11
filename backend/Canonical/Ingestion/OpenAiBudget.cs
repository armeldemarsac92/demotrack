using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class OpenAiBudget
{
    public const decimal DailyLimitUsd = 10m;
    public const string DeferredOutcome = "openai-daily-budget";

    public static async Task<(string Day, DateTime ReservedAt, bool Reserved)> ReserveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, decimal maximumCostUsd, CancellationToken token)
    {
        Task<BudgetInstant> NowAsync() => connection.QuerySingleAsync<BudgetInstant>(new CommandDefinition("""
            WITH instant AS MATERIALIZED (SELECT clock_timestamp() AS "At")
            SELECT ("At" AT TIME ZONE 'Europe/Paris')::date::text AS "Day", "At" FROM instant
            """, transaction: transaction, cancellationToken: token));
        var instant = await NowAsync();
        while (true)
        {
            var day = instant.Day;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day) VALUES (@day::date)
                ON CONFLICT DO NOTHING;
                SELECT budget_day FROM knowledge.document_analysis_daily_budget WHERE budget_day = @day::date FOR UPDATE;
                """, new { day }, transaction, cancellationToken: token));
            instant = await NowAsync();
            if (instant.Day != day)
                continue;

            var reserved = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.document_analysis_daily_budget
                SET reserved_usd = reserved_usd + @maximumCostUsd
                WHERE budget_day = @day::date AND settled_usd + reserved_usd + @maximumCostUsd <= @DailyLimitUsd
                """, new { day, maximumCostUsd, DailyLimitUsd }, transaction, cancellationToken: token));
            return (day, instant.At, reserved == 1);
        }
    }

    public static Task DeferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        string day, decimal maximumCostUsd, string reuseKey, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request
            SET outcome = @DeferredOutcome,
                next_attempt_at = (@day::date + 1)::timestamp AT TIME ZONE 'Europe/Paris',
                attempts = GREATEST(0, attempts - 1), lease_token = NULL, lease_expires_at = NULL,
                analysis_budget_wait_usd = @maximumCostUsd, analysis_budget_wait_key = @reuseKey
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new { DeferredOutcome, day, maximumCostUsd, reuseKey, claim.Kind, claim.RequestKey, claim.LeaseToken },
            transaction, cancellationToken: token));

    public static Task RecordResponseAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid attemptId,
        string responseJson, string? remoteId, string? usageJson, decimal? costUsd, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            WITH received AS (
                UPDATE knowledge.document_analysis_attempt
                SET status = 'response_received',
                    response_json = CASE WHEN payload_redacted_at IS NULL THEN @responseJson END,
                    remote_id = COALESCE(remote_id, @remoteId),
                    usage_json = COALESCE(usage_json, @usageJson::jsonb), settled_cost_usd = @costUsd,
                    updated_at = clock_timestamp()
                WHERE id = @attemptId AND (status IN ('submission_started', 'outcome_unknown') OR
                    (status = 'response_received' AND (response_json = @responseJson OR payload_redacted_at IS NOT NULL)
                     AND settled_cost_usd IS NULL AND @costUsd::numeric IS NOT NULL))
                RETURNING budget_day, reserved_cost_usd, settled_cost_usd
            )
            UPDATE knowledge.document_analysis_daily_budget AS budget
            SET reserved_usd = budget.reserved_usd - received.reserved_cost_usd,
                settled_usd = budget.settled_usd + received.settled_cost_usd
            FROM received WHERE budget.budget_day = received.budget_day AND received.settled_cost_usd IS NOT NULL
            """, new { attemptId, responseJson, remoteId, usageJson, costUsd }, transaction, cancellationToken: token));

    private sealed record BudgetInstant(string Day, DateTime At);
}
