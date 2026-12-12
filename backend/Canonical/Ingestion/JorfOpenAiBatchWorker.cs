using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class JorfOpenAiBatchWorker(NpgsqlDataSource dataSource, MobilityReadingPilot access,
    MobilityResponsesClient responses, DocumentAnalysisStore analyses, OpenAiBatchClient client,
    ILogger<JorfOpenAiBatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or NpgsqlException or JsonException)
            {
                logger.LogWarning("Suivi du lot JORF reporté ({ErrorType}, HTTP {StatusCode}).",
                    error.GetType().Name, (error as HttpRequestException)?.StatusCode);
            }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    internal async Task ProcessAsync(CancellationToken token)
    {
        if (access.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) != true ||
            access.Region is not ("Europe" or "Global") || string.IsNullOrEmpty(access.ApiKey))
            return;

        await using var connection = await dataSource.OpenConnectionAsync(token);
        const string lockKey = "jorf-openai-batch";
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(hashtextextended(@lockKey, 0))", new { lockKey }, cancellationToken: token)))
            return;
        try
        {
            var scope = new { ProjectId = access.ProjectId, PricingVersion = responses.BatchPricingVersion };
            var batch = await connection.QueryFirstOrDefaultAsync<Batch>(new CommandDefinition("""
                SELECT id, phase, input_file_id AS "InputFileId", remote_id AS "RemoteId",
                       output_file_id AS "OutputFileId", error_file_id AS "ErrorFileId",
                       created_at AS "CreatedAt", budget_day = (clock_timestamp() AT TIME ZONE 'Europe/Paris')::date AS "CurrentDay"
                FROM knowledge.document_analysis_remote_batch
                WHERE (project_id, pricing_version) = (@ProjectId, @PricingVersion)
                  AND phase <> 'done' AND next_check_at <= clock_timestamp()
                ORDER BY next_check_at, id LIMIT 1
                """, scope, cancellationToken: token));
            try
            {
                if (batch is not null)
                    await AdvanceAsync(connection, batch, token);
            }
            finally
            {
                if (!token.IsCancellationRequested)
                    await PrepareAsync(connection, scope.ProjectId!, scope.PricingVersion, token);
            }
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_unlock(hashtextextended(@lockKey, 0))",
                new { lockKey }, cancellationToken: timeout.Token));
        }
    }

    private async Task PrepareAsync(NpgsqlConnection connection, string projectId, string pricingVersion, CancellationToken token)
    {
        Plan[] lines;
        byte[] manifest;
        var id = Guid.NewGuid();
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT revision FROM ingestion.source WHERE key = 'jorf' FOR SHARE;
                WITH released AS (
                    UPDATE knowledge.document_analysis_attempt
                    SET status = 'retryable_failure', settled_cost_usd = 0, validation_outcome = 'openai-batch-unsubmitted',
                        validated_at = clock_timestamp(), updated_at = clock_timestamp()
                    WHERE (batch_project_id, pricing_version) = (@projectId, @pricingVersion)
                      AND remote_batch_id IS NULL AND status = 'submission_started'
                      AND (budget_day < (clock_timestamp() AT TIME ZONE 'Europe/Paris')::date OR payload_redacted_at IS NOT NULL)
                    RETURNING budget_day, reserved_cost_usd
                ), sums AS (SELECT budget_day, sum(reserved_cost_usd) AS cost FROM released GROUP BY budget_day)
                UPDATE knowledge.document_analysis_daily_budget AS budget
                SET reserved_usd = budget.reserved_usd - sums.cost
                FROM sums WHERE budget.budget_day = sums.budget_day
                """, new { projectId, pricingVersion }, transaction, cancellationToken: token));
            lines = (await connection.QueryAsync<Plan>(new CommandDefinition("""
                SELECT id, request_json AS "RequestJson" FROM knowledge.document_analysis_attempt
                WHERE (batch_project_id, pricing_version) = (@projectId, @pricingVersion)
                  AND status = 'submission_started' AND remote_batch_id IS NULL AND payload_redacted_at IS NULL
                  AND budget_day = (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date
                  AND submitted_at <= statement_timestamp() - interval '30 seconds'
                ORDER BY submitted_at, id FOR UPDATE
                """, new { projectId, pricingVersion }, transaction, cancellationToken: token))).ToArray();
            if (lines.Length == 0)
            {
                await transaction.CommitAsync(token);
                return;
            }
            manifest = EncodeManifest(lines);
            var manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(manifest));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.document_analysis_remote_batch (id, project_id, pricing_version, budget_day, manifest_sha256, phase)
                SELECT @id, @projectId, @pricingVersion, budget_day, @manifestSha256, 'uploading'
                FROM knowledge.document_analysis_attempt WHERE id = @first;
                UPDATE knowledge.document_analysis_attempt SET remote_batch_id = @id WHERE id = ANY(@members)
                """, new { id, projectId, pricingVersion, manifestSha256, first = lines[0].Id, members = lines.Select(line => line.Id).ToArray() },
                transaction, cancellationToken: token));
            await transaction.CommitAsync(token);
        }
        await DeferAsync(connection, id, token);
        if (await HasWithdrawnAsync(connection, id, token))
        {
            await ReleaseAsync(connection, id, "openai-batch-unsubmitted", token);
            return;
        }
        try
        {
            var input = await client.UploadAsync(id, manifest, token);
            await SetInputAsync(connection, id, input, token);
        }
        catch (HttpRequestException error) when (Refused(error.StatusCode))
        {
            await ReleaseAsync(connection, id, "openai-batch-upload-refused", token);
        }
    }

    private async Task AdvanceAsync(NpgsqlConnection connection, Batch batch, CancellationToken token)
    {
        await DeferAsync(connection, batch.Id, token);
        switch (batch.Phase)
        {
            case "uploading":
                var input = await client.FindInputAsync(batch.Id, batch.CreatedAt, token);
                if (input is not null)
                    await SetInputAsync(connection, batch.Id, input, token);
                else if (!batch.CurrentDay)
                    await ReleaseAsync(connection, batch.Id, "openai-batch-upload-outcome-unknown", token);
                break;
            case "uploaded":
                if (!batch.CurrentDay || await HasWithdrawnAsync(connection, batch.Id, token))
                {
                    await ReleaseAsync(connection, batch.Id, "openai-batch-unsubmitted", token);
                    break;
                }
                var prepared = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE knowledge.document_analysis_remote_batch SET phase = 'creating'
                    WHERE id = @Id AND budget_day = (clock_timestamp() AT TIME ZONE 'Europe/Paris')::date
                    """, batch, cancellationToken: token));
                if (prepared != 1)
                {
                    await ReleaseAsync(connection, batch.Id, "openai-batch-unsubmitted", token);
                    break;
                }
                try
                {
                    var created = await client.CreateAsync(batch.Id, batch.InputFileId!, token);
                    await SaveAsync(connection, batch.Id, created, token);
                }
                catch (HttpRequestException error) when (Refused(error.StatusCode))
                {
                    await ReleaseAsync(connection, batch.Id, "openai-batch-create-refused", token);
                }
                break;
            case "creating":
                var found = await client.FindAsync(batch.Id, batch.InputFileId!, batch.CreatedAt, token);
                if (found is not null)
                    await SaveAsync(connection, batch.Id, found, token);
                else if (DateTimeOffset.UtcNow - batch.CreatedAt >= TimeSpan.FromDays(3))
                    await CompleteAsync(connection, batch.Id, "create-outcome-unknown", token);
                break;
            case "submitted":
                await ProcessRemoteAsync(connection, batch, token);
                break;
            case "deleting":
                foreach (var fileId in new[] { batch.OutputFileId, batch.ErrorFileId, batch.InputFileId }.OfType<string>().Distinct())
                    await client.DeleteFileAsync(fileId, token);
                await WriteAsync(connection, """
                    UPDATE knowledge.document_analysis_remote_batch SET phase = 'done' WHERE id = @Id
                    """, batch, token);
                break;
        }
    }

    private async Task ProcessRemoteAsync(NpgsqlConnection connection, Batch batch, CancellationToken token)
    {
        var remote = await client.ReadAsync(batch.RemoteId!, token);
        if (remote.InputFileId != batch.InputFileId)
            throw new InvalidDataException("Le fichier d’entrée du lot JORF a changé.");
        await SaveAsync(connection, batch.Id, remote, token);
        if (remote.Status == "failed")
        {
            await ReleaseAsync(connection, batch.Id, "openai-batch-validation-refused", token);
            return;
        }
        if (remote.Status is not ("completed" or "expired" or "cancelled"))
        {
            if (remote.Status != "cancelling" && await HasWithdrawnAsync(connection, batch.Id, token))
                await SaveAsync(connection, batch.Id, await client.CancelAsync(remote.Id, token), token);
            return;
        }

        var pending = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM knowledge.document_analysis_attempt
            WHERE remote_batch_id = @Id AND status IN ('submission_started', 'outcome_unknown')
            """, batch, cancellationToken: token))).ToDictionary(id => id, _ => (ResultLine?)null);
        var seen = new HashSet<Guid>();
        foreach (var file in new[] { remote.OutputFileId, remote.ErrorFileId }.OfType<string>())
        {
            byte[] content;
            try
            {
                content = await client.ReadFileAsync(file, token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound &&
                DateTime.UtcNow - batch.CreatedAt > TimeSpan.FromDays(4))
            {
                continue;
            }
            using var reader = new StringReader(Encoding.UTF8.GetString(content));
            while (await reader.ReadLineAsync(token) is { } line)
            {
                var result = ReadLine(line);
                if (result is not null && pending.ContainsKey(result.AttemptId))
                    pending[result.AttemptId] = seen.Add(result.AttemptId) ? result : null;
            }
        }
        foreach (var (attemptId, result) in pending)
        {
            if (result?.Response is { } body)
                await RecordResponseAsync(connection, attemptId, body, token);
            else if (result?.Failure is { } failure)
                await analyses.RecordFailureAsync(attemptId, failure, retryable: true, token);
            else
                await analyses.MarkUnknownAsync(attemptId, token);
        }
        await CompleteAsync(connection, batch.Id, remote.Status, token);
    }

    private Task RecordResponseAsync(NpgsqlConnection connection, Guid attemptId, JsonElement body, CancellationToken token)
    {
        var responseId = ReadString(body, "id");
        var usageJson = body.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
            ? usage.GetRawText() : null;
        return OpenAiBudget.RecordResponseAsync(connection, null, attemptId, body.GetRawText(), responseId, usageJson,
            usageJson is null ? null : responses.Cost(usage) * MobilityResponsesClient.BatchRate, token);
    }

    private static Task ReleaseAsync(NpgsqlConnection connection, Guid id, string outcome, CancellationToken token) =>
        WriteAsync(connection, """
            WITH released AS (
                UPDATE knowledge.document_analysis_attempt
                SET status = 'retryable_failure', settled_cost_usd = 0, validation_outcome = @outcome,
                    validated_at = clock_timestamp(), updated_at = clock_timestamp()
                WHERE remote_batch_id = @id AND status = 'submission_started'
                RETURNING budget_day, reserved_cost_usd
            ), released_budget AS (
                UPDATE knowledge.document_analysis_daily_budget AS budget SET reserved_usd = budget.reserved_usd - sums.cost
                FROM (SELECT budget_day, sum(reserved_cost_usd) AS cost FROM released GROUP BY budget_day) AS sums
                WHERE budget.budget_day = sums.budget_day
            )
            UPDATE knowledge.document_analysis_remote_batch
            SET phase = 'deleting', provider_status = coalesce(provider_status, @outcome), next_check_at = clock_timestamp()
            WHERE id = @id
            """, new { id, outcome }, token);

    private static Task CompleteAsync(NpgsqlConnection connection, Guid id, string providerStatus, CancellationToken token) =>
        WriteAsync(connection, """
            WITH unknown AS (
                UPDATE knowledge.document_analysis_attempt SET status = 'outcome_unknown', updated_at = clock_timestamp()
                WHERE remote_batch_id = @id AND status IN ('submission_started', 'outcome_unknown')
            )
            UPDATE knowledge.document_analysis_remote_batch
            SET phase = 'deleting', provider_status = @providerStatus, next_check_at = clock_timestamp()
            WHERE id = @id
            """, new { id, providerStatus }, token);

    private static Task<bool> HasWithdrawnAsync(NpgsqlConnection connection, Guid id, CancellationToken token) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM knowledge.document_analysis_attempt AS attempt
                WHERE remote_batch_id = @id AND (payload_redacted_at IS NOT NULL OR NOT EXISTS (
                    SELECT FROM knowledge.document_analysis_binding AS binding
                    JOIN knowledge.enrichment_request AS request
                        USING (kind, request_key, input_revision, documentary_generation)
                    WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
                      AND NOT knowledge.document_analysis_withdrawn(binding.kind, binding.catalogue_observation_id,
                          binding.request_key, binding.document_version, binding.document_sha256, binding.attempt_id,
                          binding.document_aliases)))
            )
            """, new { id }, cancellationToken: token));

    private static Task SetInputAsync(NpgsqlConnection connection, Guid id, string input, CancellationToken token) =>
        WriteAsync(connection, """
            UPDATE knowledge.document_analysis_remote_batch
            SET phase = 'uploaded', input_file_id = @input, next_check_at = clock_timestamp()
            WHERE id = @id
            """, new { id, input }, token);

    private static Task SaveAsync(NpgsqlConnection connection, Guid id, OpenAiBatchState remote, CancellationToken token) =>
        WriteAsync(connection, """
            UPDATE knowledge.document_analysis_remote_batch
            SET phase = 'submitted', remote_id = @RemoteId, provider_status = @Status,
                output_file_id = coalesce(@OutputFileId, output_file_id), error_file_id = coalesce(@ErrorFileId, error_file_id)
            WHERE id = @id
            """, new { id, RemoteId = remote.Id, remote.Status, remote.OutputFileId, remote.ErrorFileId }, token);

    private static Task DeferAsync(NpgsqlConnection connection, Guid id, CancellationToken token) =>
        WriteAsync(connection, """
            UPDATE knowledge.document_analysis_remote_batch SET next_check_at = clock_timestamp() + interval '1 minute'
            WHERE id = @id
            """, new { id }, token);

    private static Task WriteAsync(NpgsqlConnection connection, string sql, object parameters, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: token));

    private static bool Refused(HttpStatusCode? status) => status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or
        HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or
        HttpStatusCode.TooManyRequests;

    private static ResultLine? ReadLine(string line)
    {
        try
        {
            using var record = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = record.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Guid.TryParseExact(ReadString(root, "custom_id"), "N", out var id))
                return null;
            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("status_code", out var code) && code.ValueKind == JsonValueKind.Number &&
                code.TryGetInt32(out var status))
            {
                if (status == 200 && response.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
                    return new ResultLine(id, body.Clone(), null);
                if (Refused((HttpStatusCode)status))
                    return new ResultLine(id, null, "openai-batch-line-refused");
            }
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                ReadString(error, "code") == "batch_expired")
                return new ResultLine(id, null, "openai-batch-line-unexecuted");
            return new ResultLine(id, null, null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? DocumentResponsesRun.ReadString(value) : null;

    private static byte[] EncodeManifest(Plan[] plans)
    {
        var builder = new StringBuilder();
        foreach (var plan in plans)
            builder.Append("{\"custom_id\":\"").Append(plan.Id.ToString("N")).Append("\",\"method\":\"POST\",")
                .Append("\"url\":\"/v1/responses\",\"body\":").Append(plan.RequestJson).Append("}\n");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private sealed record Plan(Guid Id, string RequestJson);
    private sealed record ResultLine(Guid AttemptId, JsonElement? Response, string? Failure);
    private sealed record Batch(Guid Id, string Phase, string? InputFileId, string? RemoteId, string? OutputFileId,
        string? ErrorFileId, DateTime CreatedAt, bool CurrentDay);
}
