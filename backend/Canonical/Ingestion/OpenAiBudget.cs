using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OpenAiRequest(string Json, decimal MaximumCostUsd, string PricingVersion)
{
    public override string ToString() => $"{nameof(OpenAiRequest)} {{ MaximumCostUsd = {MaximumCostUsd} }}";
    public string ComputeSha256() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Json)));
}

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

    private sealed record BudgetInstant(string Day, DateTime At);
}
