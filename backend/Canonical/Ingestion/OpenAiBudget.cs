using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OpenAiRequest(string Json, decimal MaximumCostUsd, string PricingVersion, string? BatchDestination = null)
{
    public override string ToString() => $"{nameof(OpenAiRequest)} {{ MaximumCostUsd = {MaximumCostUsd} }}";
    public string ComputeSha256() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Json)));
}

internal static class OpenAiBudget
{
    public const decimal DailyLimitUsd = 10m;
    public const string DeferredOutcome = "openai-daily-budget";

    public static async Task<(string Day, DateTime ReservedAt, bool Reserved)> ReserveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, decimal maximumCostUsd, CancellationToken token, EnrichmentClaim? deferred = null,
        string[]? preferredRequests = null)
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

            // A settlement can make a priority quote affordable after its claim was skipped.
            // Check those quotes and active priority leases with the same locked balance.
            var reserved = await connection.ExecuteAsync(new CommandDefinition("""
                WITH funds AS (
                    SELECT budget_day, @DailyLimitUsd - settled_usd - reserved_usd AS available_usd
                    FROM knowledge.document_analysis_daily_budget WHERE budget_day = @day::date
                )
                UPDATE knowledge.document_analysis_daily_budget AS budget
                SET reserved_usd = budget.reserved_usd + @maximumCostUsd
                FROM funds
                WHERE budget.budget_day = funds.budget_day AND @maximumCostUsd <= funds.available_usd
                  AND (@lease::uuid IS NULL OR NOT EXISTS (
                      SELECT FROM knowledge.enrichment_request pending
                      WHERE pending.kind = @kind AND pending.priority > 0 AND pending.continuation IS NULL
                        AND (pending.lease_token <> @lease AND pending.lease_expires_at > statement_timestamp()
                            OR pending.lease_token IS NULL AND pending.outcome = @DeferredOutcome
                               AND ('reading:' || pending.request_key) = ANY(@preferredRequests)
                               AND pending.analysis_budget_wait_usd <= funds.available_usd
                               AND EXISTS (SELECT FROM ingestion.available_document_reading reading
                                           WHERE reading.id = pending.input_revision)
                               AND NOT EXISTS (SELECT FROM knowledge.enrichment_provider_cooldown cooldown
                                               WHERE cooldown.provider = pending.kind
                                                 AND cooldown.blocked_until > statement_timestamp()))))
                """, new
            {
                day,
                maximumCostUsd,
                DailyLimitUsd,
                DeferredOutcome,
                lease = deferred?.LeaseToken,
                kind = deferred?.Kind,
                preferredRequests = preferredRequests ?? []
            },
                transaction, cancellationToken: token));
            return (day, instant.At, reserved == 1);
        }
    }

    private sealed record BudgetInstant(string Day, DateTime At);
}
