using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record DocumentBatchSource(string Source, Func<bool> CanSubmit,
    Func<NpgsqlConnection, long[], CancellationToken, Task<HashSet<long>>> Allowed,
    Func<DocumentExtraction, CancellationToken, Task<SnapshotResult?>> Resume)
{
    internal bool DataError(Exception error, ILogger? logger, CancellationToken token)
    {
        if (logger is null || token.IsCancellationRequested || error is not (JsonException or InvalidDataException or FormatException
            or PostgresException { SqlState: "P0001" } or PostgresException { SqlState: ['2', '2', ..] }))
            return false;
        logger.LogWarning("Lecture documentaire {Source} interrompue ({ExceptionType})", Source, error.GetType().Name);
        return true;
    }
}

// Delivery changes the envelope and the tariff only. The original bindings,
// reservations and response converter remain authoritative for each line.
internal sealed class DocumentBatches(NpgsqlDataSource dataSource, LunaResponses client,
    IReadOnlyDictionary<string, DocumentBatchSource> sources, ILogger? logger)
{
    private sealed record Batch(Guid Id, string Phase, string? Input, string? Remote, string? Output, string? Errors,
        DateTime CreatedAt, bool UploadMissing, string Digest);
    private sealed record Line(Guid Id, string? Body, string Digest, bool Today);
    private sealed record Result(Guid Id, string? Body, (string Outcome, DateTimeOffset? RetryAt)? Refusal = null,
        bool Unexecuted = false);
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    internal async Task ProcessAsync(CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var scope = new { client.Destination, client.BatchPricingVersion };
        const string key = "hashtextextended('document-batches:' || @Destination, 0)";
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition($"SELECT pg_try_advisory_lock({key})",
                scope, cancellationToken: token)))
            return;
        try
        {
            var batch = await db.QuerySingleOrDefaultAsync<Batch>(new CommandDefinition("""
                UPDATE knowledge.document_analysis_remote_batch SET next_check_at = clock_timestamp() + interval '15 seconds'
                WHERE id = (
                    SELECT id FROM knowledge.document_analysis_remote_batch
                    WHERE (project_id, pricing_version) = (@Destination, @BatchPricingVersion)
                      AND phase <> 'done' AND next_check_at <= statement_timestamp()
                    ORDER BY next_check_at, id LIMIT 1)
                RETURNING id, phase, input_file_id AS "Input", remote_id AS "Remote", output_file_id AS "Output",
                    error_file_id AS "Errors", created_at AS "CreatedAt",
                    provider_status IS NOT DISTINCT FROM 'upload-missing' AS "UploadMissing", manifest_sha256 AS "Digest"
                """, scope, cancellationToken: token));
            if (batch is not null)
            {
                try
                {
                    await AdvanceAsync(db, batch, token);
                }
                catch (Exception error) when (RemoteFailure(error, token))
                {
                    await PostponeAsync(db, batch.Id, error, token);
                }
            }
            // A partial file must not monopolize polling while its completed
            // lines already have enough evidence to move to normalization.
            await PrepareAsync(db, token);
        }
        finally
        {
            await db.ExecuteAsync(new CommandDefinition($"SELECT pg_advisory_unlock({key})", scope));
        }
    }

    private static bool RemoteFailure(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested &&
        error is HttpRequestException or IOException or InvalidDataException or JsonException
            or DecoderFallbackException or OperationCanceledException;

    // Leave the manifest and reservation intact. An error after a POST is not
    // evidence of non-execution. Other batches and local admission can proceed.
    private static Task PostponeAsync(NpgsqlConnection db, Guid id, Exception error, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition($"""
            WITH {EnrichmentQueue.Cooldown}
            UPDATE knowledge.document_analysis_remote_batch
            SET next_check_at = greatest(next_check_at, @next)
            WHERE id = @id AND phase <> 'done'
            """, new
        {
            id,
            DocumentExtraction.Kind,
            next = (error as OpenAiBatchException)?.RetryAt ?? DateTimeOffset.UtcNow.AddMinutes(1),
            BlockedUntil = error is OpenAiBatchException { StatusCode: HttpStatusCode.TooManyRequests } rateLimit
                ? (DateTimeOffset?)rateLimit.RetryAt : null
        }, cancellationToken: token));

    // A compatible answer can serve multiple editions. Only a live binding for this
    // exact request and destination can authorize a transfer, even after a restart.
    private async Task<Dictionary<Guid, string>> AllowedAsync(NpgsqlConnection db, Guid[] attempts, bool sending,
        CancellationToken token)
    {
        var bindings = await db.QueryAsync<(Guid Attempt, string Source, long Document)>(new CommandDefinition("""
            SELECT b.attempt_id, d.source, d.id
            FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
            JOIN knowledge.enrichment_request q ON q.input_revision = d.id AND q.kind = @Kind
                AND b.request_key = 'reading:' || q.request_key AND q.continuation = b.attempt_id::text
            WHERE b.attempt_id = ANY(@attempts) AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
              AND a.batch_project_id = d.analysis_input ->> 'Destination'
              AND (a.raw_attempt_id IS NULL OR EXISTS (SELECT FROM knowledge.document_raw_facts r
                  WHERE (r.input_document_id, r.id, r.facts_sha256) = (d.id, a.raw_attempt_id, a.raw_facts_sha256)))
            """, new { attempts, DocumentExtraction.Kind }, cancellationToken: token));
        Dictionary<Guid, string> allowed = [];
        foreach (var group in bindings.GroupBy(b => b.Source))
        {
            if (!sources.TryGetValue(group.Key, out var source))
                continue;
            try
            {
                if (sending && !source.CanSubmit())
                    continue;
                var documents = await source.Allowed(db, group.Select(b => b.Document).Distinct().ToArray(), token);
                foreach (var binding in group)
                    if (documents.Contains(binding.Document))
                        allowed[binding.Attempt] = group.Key;
            }
            catch (Exception error) when (source.DataError(error, logger, token))
            {
                // A failed eligibility check never authorizes a transfer.
            }
        }
        return allowed;
    }

    // A provider delay stops new submissions, not revocations, refunds or file cleanup.
    private static Task<bool> ProviderReadyAsync(NpgsqlConnection db, CancellationToken token) =>
        db.ExecuteScalarAsync<bool>(new CommandDefinition($"SELECT {EnrichmentQueue.ProviderReady}",
            new { DocumentExtraction.Kind }, cancellationToken: token));

    private async Task PrepareAsync(NpgsqlConnection db, CancellationToken token)
    {
        var lines = (await db.QueryAsync<Line>(new CommandDefinition("""
            SELECT id, request_json AS "Body", request_sha256 AS "Digest",
                   budget_day = (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date AS "Today"
            FROM knowledge.document_analysis_attempt
            WHERE (batch_project_id, pricing_version) = (@Destination, @BatchPricingVersion)
              AND remote_batch_id IS NULL AND status = 'submission_started'
            ORDER BY budget_day, submitted_at, id LIMIT 50000
            """, new { client.Destination, client.BatchPricingVersion }, cancellationToken: token))).ToArray();
        if (lines.Length == 0)
            return;

        var allowed = await AllowedAsync(db, lines.Select(l => l.Id).ToArray(), true, token);
        string? owner = null;
        using var buffer = new MemoryStream();
        List<Guid> members = [], skipped = [];
        foreach (var line in lines)
        {
            if (!line.Today || !allowed.TryGetValue(line.Id, out var source) || line.Body is null || DocumentExtraction.Digest(line.Body) != line.Digest)
            {
                skipped.Add(line.Id);
                continue;
            }

            // Cancellation is per remote batch. Leave other sources in their
            // original order for the next file, with their reservations intact.
            owner ??= source;
            if (owner != source)
                continue;

            var bytes = Encoding.UTF8.GetBytes($$"""{"custom_id":"{{line.Id:N}}","method":"POST","url":"/v1/responses","body":{{line.Body}}}""" + "\n");
            if (buffer.Length + bytes.Length > 200_000_000)
                break;
            members.Add(line.Id);
            buffer.Write(bytes);
        }
        if (skipped.Count > 0)
            await DocumentAnalysisStore.ReleaseAsync(db, [.. skipped], "openai-batch-unsubmitted", true, token);
        if (members.Count == 0 || !await ProviderReadyAsync(db, token))
            return;

        var id = Guid.NewGuid();
        var manifest = buffer.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(manifest));
        // Persist intent before either non-idempotent POST. After interruption only
        // look up this exact file name or the job with this metadata and input.
        await db.ExecuteAsync(new CommandDefinition("""
            WITH created AS (
                INSERT INTO knowledge.document_analysis_remote_batch (id, project_id, pricing_version, budget_day, manifest_sha256, phase)
                SELECT @id, batch_project_id, pricing_version, budget_day, @digest, 'uploading'
                FROM knowledge.document_analysis_attempt WHERE id = @first RETURNING id
            )
            UPDATE knowledge.document_analysis_attempt SET remote_batch_id = created.id
            FROM created WHERE document_analysis_attempt.id = ANY(@ids)
            """, new { id, digest, first = members[0], ids = members.ToArray() }, cancellationToken: token));
        if ((await AllowedAsync(db, [.. members], true, token)).Count != members.Count)
        {
            await ReleaseAsync(db, id, "unsubmitted", token);
            return;
        }
        try
        {
            var file = await client.UploadAsync(id, manifest, token);
            await UploadedAsync(db, id, file, token);
        }
        catch (OpenAiBatchException error) when (LunaResponses.Refusal(error.StatusCode, error.RetryAt) is { } refusal)
        {
            await ReleaseRefusalAsync(db, await PendingAsync(db, id, token), refusal, token);
            await CompleteAsync(db, id, "upload-refused", token);
        }
        catch (Exception error) when (RemoteFailure(error, token))
        {
            await PostponeAsync(db, id, error, token);
        }
    }

    private async Task AdvanceAsync(NpgsqlConnection db, Batch batch, CancellationToken token)
    {
        switch (batch.Phase)
        {
            case "uploading":
                var file = await client.FindInputAsync(batch.Id, batch.CreatedAt, token);
                if (file is not null)
                {
                    if (await client.MatchesAsync(file, batch.Digest, token))
                        await UploadedAsync(db, batch.Id, file, token);
                    else
                        await db.ExecuteAsync(new CommandDefinition("""
                            UPDATE knowledge.document_analysis_remote_batch SET provider_status = NULL WHERE id = @Id
                            """, batch, cancellationToken: token));
                }
                else if (batch.UploadMissing)
                    await ReleaseAsync(db, batch.Id, "upload-not-found", token);
                else
                    // The first complete negative listing may precede file visibility after an interrupted POST.
                    await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE knowledge.document_analysis_remote_batch
                        SET provider_status = 'upload-missing', next_check_at = clock_timestamp() + interval '1 minute'
                        WHERE id = @Id
                        """, batch, cancellationToken: token));
                break;
            case "uploaded":
                var permitted = await PermittedAsync(true);
                if (permitted && !await ProviderReadyAsync(db, token))
                    return;
                if (!permitted || await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE knowledge.document_analysis_remote_batch SET phase = 'creating'
                    WHERE id = @Id AND budget_day = (clock_timestamp() AT TIME ZONE 'Europe/Paris')::date
                    """, batch, cancellationToken: token)) == 0)
                {
                    await ReleaseAsync(db, batch.Id, "unsubmitted", token);
                    return;
                }
                try
                {
                    var remote = await client.CreateAsync(batch.Id, batch.Input!, token);
                    await SubmittedAsync(db, batch.Id, remote, token);
                }
                catch (OpenAiBatchException error) when (LunaResponses.Refusal(error.StatusCode, error.RetryAt) is { } refusal)
                {
                    await ReleaseRefusalAsync(db, await PendingAsync(db, batch.Id, token), refusal, token);
                    await CompleteAsync(db, batch.Id, "create-refused", token);
                }
                break;
            case "creating":
                var found = await client.FindAsync(batch.Id, batch.CreatedAt, token);
                if (found is not null)
                    await SubmittedAsync(db, batch.Id, found, token);
                else if (DateTime.UtcNow - batch.CreatedAt > TimeSpan.FromDays(4))
                    await CompleteAsync(db, batch.Id, "create-outcome-unknown", token);
                break;
            case "submitted":
                var state = await client.ReadAsync(batch.Remote!, token);
                await SubmittedAsync(db, batch.Id, state, token);
                if (state.Status == "failed" && (state.OutputFileId ?? batch.Output) is null &&
                    (state.ErrorFileId ?? batch.Errors) is null)
                {
                    await DocumentAnalysisStore.ReleaseAsync(db, await PendingAsync(db, batch.Id, token),
                        "openai-rejected", false, token);
                    await CompleteAsync(db, batch.Id, "validation-refused", token);
                }
                else if (state.Status is "completed" or "expired" or "cancelled" or "failed")
                    await ReceiveAsync(db, batch, state, token);
                else if (state.Status != "cancelling" && !await PermittedAsync(false))
                    await SubmittedAsync(db, batch.Id, await client.CancelAsync(state.Id, token), token);
                break;
            case "deleting":
                foreach (var id in new[] { batch.Output, batch.Errors, batch.Input }.OfType<string>().Distinct())
                    await client.DeleteFileAsync(id, token);
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE knowledge.document_analysis_remote_batch SET phase = 'done' WHERE id = @Id
                    """, batch, cancellationToken: token));
                break;
        }

        async Task<bool> PermittedAsync(bool sending)
        {
            var ids = await PendingAsync(db, batch.Id, token);
            return ids.Length > 0 && (await AllowedAsync(db, ids, sending, token)).Count == ids.Length;
        }
    }

    private async Task ReceiveAsync(NpgsqlConnection db, Batch batch, OpenAiBatchState remote, CancellationToken token)
    {
        var pending = (await PendingAsync(db, batch.Id, token)).ToDictionary(id => id, _ => (Result?)null);
        var seen = new HashSet<Guid>();
        foreach (var file in new[] { remote.OutputFileId ?? batch.Output, remote.ErrorFileId ?? batch.Errors }.OfType<string>().Distinct())
        {
            try
            {
                await foreach (var line in client.ReadFileAsync(file, token))
                {
                    if (Parse(line) is { } result && pending.ContainsKey(result.Id))
                        pending[result.Id] = seen.Add(result.Id) ? result : null;
                }
            }
            catch (Exception error) when (RemoteFailure(error, token))
            {
                // Settle complete lines even when the companion file is unavailable.
                if (error is not HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                    await PostponeAsync(db, batch.Id, error, token);
            }
        }

        var store = new DocumentAnalysisStore(dataSource);
        var incomplete = false;
        foreach (var (id, result) in pending)
        {
            if (result?.Body is { } body)
                await client.RecordAsync(store, id, body, true, token);
            else if (result?.Refusal is { } refusal)
                await ReleaseRefusalAsync(db, [id], refusal, token);
            else if (result?.Unexecuted == true)
                await DocumentAnalysisStore.ReleaseAsync(db, [id], "openai-batch-unexecuted", true, token);
            else
                incomplete = true;
        }

        // A terminal status can precede a complete file. Keep unresolved reservations
        // even after the 24-hour execution window and the three days of file retention.
        if (!incomplete || DateTime.UtcNow - batch.CreatedAt > TimeSpan.FromDays(4))
            await CompleteAsync(db, batch.Id, remote.Status, token);
    }

    private static Result? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, Strict);
            var line = doc.RootElement;
            if (!Guid.TryParseExact(line.GetProperty("custom_id").GetString(), "N", out var id))
                return null;
            if (line.TryGetProperty("response", out var reply) && reply.ValueKind == JsonValueKind.Object)
            {
                var status = (HttpStatusCode)reply.GetProperty("status_code").GetInt32();
                return status == HttpStatusCode.OK && reply.GetProperty("body").ValueKind == JsonValueKind.Object
                    ? new(id, reply.GetProperty("body").GetRawText())
                    : new(id, null, LunaResponses.Refusal(status));
            }
            return new(id, null, Unexecuted: line.GetProperty("error").GetProperty("code").GetString()
                is "batch_expired" or "batch_cancelled");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static Task ReleaseRefusalAsync(NpgsqlConnection db, Guid[] ids,
        (string Outcome, DateTimeOffset? RetryAt) refusal, CancellationToken token) =>
        DocumentAnalysisStore.ReleaseAsync(db, ids, refusal.Outcome, refusal.RetryAt.HasValue, token, retryAt: refusal.RetryAt);

    private static async Task<Guid[]> PendingAsync(NpgsqlConnection db, Guid id, CancellationToken token) =>
        (await db.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM knowledge.document_analysis_attempt
            WHERE remote_batch_id = @id AND status IN ('submission_started', 'outcome_unknown')
            """, new { id }, cancellationToken: token))).ToArray();

    private static Task UploadedAsync(NpgsqlConnection db, Guid id, string file, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.document_analysis_remote_batch
            SET input_file_id = @file, phase = 'uploaded', provider_status = NULL, next_check_at = clock_timestamp()
            WHERE id = @id
            """, new { id, file }, cancellationToken: token));

    private static async Task SubmittedAsync(NpgsqlConnection db, Guid id, OpenAiBatchState state, CancellationToken token)
    {
        if (await db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.document_analysis_remote_batch
            SET remote_id = @remote, output_file_id = coalesce(@OutputFileId, output_file_id),
                error_file_id = coalesce(@ErrorFileId, error_file_id), phase = 'submitted', provider_status = @Status
            WHERE id = @id AND input_file_id = @InputFileId AND (remote_id IS NULL OR remote_id = @remote)
            """, new { id, remote = state.Id, state.InputFileId, state.OutputFileId, state.ErrorFileId, state.Status },
            cancellationToken: token)) != 1)
            throw new InvalidDataException("OpenAI returned an unrelated batch.");
    }

    private static async Task ReleaseAsync(NpgsqlConnection db, Guid id, string reason, CancellationToken token)
    {
        await DocumentAnalysisStore.ReleaseAsync(db, await PendingAsync(db, id, token), reason, true, token);
        await CompleteAsync(db, id, reason, token);
    }

    private static Task CompleteAsync(NpgsqlConnection db, Guid id, string outcome, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.document_analysis_attempt SET status = 'outcome_unknown', updated_at = clock_timestamp()
            WHERE remote_batch_id = @id AND status = 'submission_started';
            UPDATE knowledge.document_analysis_remote_batch
            SET phase = 'deleting', provider_status = @outcome, next_check_at = clock_timestamp() WHERE id = @id
            """, new { id, outcome }, cancellationToken: token));
}
