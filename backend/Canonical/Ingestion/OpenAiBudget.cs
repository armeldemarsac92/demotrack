using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OpenAiRequest(string Json, decimal MaximumCostUsd, string PricingVersion)
{
    public string ComputeSha256() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Json)));
}

internal static class OpenAiBudget
{
    public const decimal DailyLimitUsd = 10m;
    public const string DeferredOutcome = "openai-daily-budget";

    public static async Task<DocumentAnalysisStart> StartAttemptAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, EnrichmentClaim claim, string reuseKey, string model, string contractVersion,
        string promptVersion, string schemaVersion, OpenAiRequest request, string? requestSha256, CancellationToken token,
        string? batchProjectId = null)
    {
        if (request.MaximumCostUsd > DailyLimitUsd)
            return new(DocumentAnalysisStartKind.TooExpensive);

        var (budgetDay, reservedAt, reserved) = await ReserveAsync(connection, transaction, request.MaximumCostUsd, token);
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);
        if (!reserved)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.enrichment_request
                SET outcome = @DeferredOutcome,
                    next_attempt_at = (@budgetDay::date + 1)::timestamp AT TIME ZONE 'Europe/Paris',
                    attempts = GREATEST(0, attempts - 1), lease_token = NULL, lease_expires_at = NULL,
                    analysis_budget_wait_usd = @MaximumCostUsd, analysis_budget_wait_key = @reuseKey
                WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
                """, new { DeferredOutcome, budgetDay, request.MaximumCostUsd, reuseKey, claim.Kind, claim.RequestKey, claim.LeaseToken },
                transaction, cancellationToken: token));
            return new(DocumentAnalysisStartKind.BudgetDeferred);
        }

        var attemptId = Guid.NewGuid();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.document_analysis_attempt (id, reuse_key, model, contract_version, prompt_version,
                schema_version, pricing_version, request_sha256, request_json, origin_kind, origin_request_key,
                origin_lease_token, budget_day, reserved_cost_usd, status, submitted_at, batch_project_id)
            VALUES (@attemptId, @reuseKey, @model, @contractVersion, @promptVersion, @schemaVersion, @PricingVersion,
                @requestSha256, @Json, @Kind, @RequestKey, @LeaseToken, @budgetDay::date,
                @MaximumCostUsd, 'submission_started', @reservedAt, @batchProjectId)
            """, new
        {
            attemptId, reuseKey, model, contractVersion, promptVersion, schemaVersion, request.PricingVersion,
            requestSha256 = requestSha256 ?? request.ComputeSha256(), request.Json,
            claim.Kind, claim.RequestKey, claim.LeaseToken, budgetDay, reservedAt, request.MaximumCostUsd, batchProjectId
        }, transaction, cancellationToken: token));
        return new(DocumentAnalysisStartKind.Submit, new(attemptId, request.Json, null, null, contractVersion));
    }

    private static async Task<(string Day, DateTime ReservedAt, bool Reserved)> ReserveAsync(NpgsqlConnection connection,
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
