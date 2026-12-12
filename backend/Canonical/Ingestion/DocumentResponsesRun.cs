using System.Net;
using System.Text.Json;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class DocumentResponsesRun(MobilityResponsesClient responses, DocumentAnalysisStore analyses)
{
    public async Task<EnrichmentResult> ReadAsync(EnrichmentClaim claim, DocumentAnalysisInput input,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<OpenAiRequest?>> prepare,
        Func<DocumentAnalysisAttempt, string, CancellationToken, Task<EnrichmentResult>> accept, CancellationToken token,
        ResponsesDestination? destination = null, Func<bool>? stillAuthorized = null)
    {
        var start = await analyses.BeginAsync(claim, input, prepare, token);
        switch (start.Kind)
        {
            case DocumentAnalysisStartKind.BudgetDeferred:
                return new EnrichmentResult(DocumentAnalysisStore.BudgetDeferredOutcome, AlreadySettled: true);
            case DocumentAnalysisStartKind.BatchPending:
                return new EnrichmentResult(DocumentAnalysisStore.BatchPendingOutcome, AlreadySettled: true);
            case DocumentAnalysisStartKind.InProgress:
                return new EnrichmentResult("openai-in-progress", TimeSpan.FromMinutes(2));
            case DocumentAnalysisStartKind.Unknown:
                return new EnrichmentResult("openai-outcome-unknown", Continuation: start.Attempt?.Id.ToString());
            case DocumentAnalysisStartKind.TooExpensive:
                return new EnrichmentResult("openai-too-expensive");
            case DocumentAnalysisStartKind.InputTooLarge:
                return new EnrichmentResult("input-too-large");
            case DocumentAnalysisStartKind.NoProviderAccess:
                return new EnrichmentResult("openai-access-pending", TimeSpan.FromHours(1));
            case DocumentAnalysisStartKind.Withdrawn:
                return new EnrichmentResult("withdrawn");
            case DocumentAnalysisStartKind.RecoveryInputChanged:
                return new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged);
            case DocumentAnalysisStartKind.Superseded:
                return new EnrichmentResult("superseded", claim.ResumeResponse ? null : TimeSpan.FromMinutes(1));
        }

        var attempt = start.Attempt ?? throw new InvalidOperationException("Tentative OpenAI absente.");
        if (start.Kind == DocumentAnalysisStartKind.Submit)
        {
            if (stillAuthorized is not null)
            {
                const string outcome = "transfer-pending";
                var authorized = false;
                try
                {
                    authorized = await analyses.MaySubmitAsync(attempt.Id, claim, input, token) && stillAuthorized();
                }
                finally
                {
                    if (!authorized)
                    {
                        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await analyses.RecordFailureAsync(attempt.Id, outcome, retryable: true, persist.Token);
                    }
                }
                if (!authorized)
                    return new EnrichmentResult(outcome, TimeSpan.FromDays(1));
            }
            return await SubmitAsync(attempt, claim, input, accept, token, destination);
        }

        return attempt.ResponseJson is { } responseJson
            ? await accept(attempt, responseJson, token)
            : new EnrichmentResult(attempt.FailureOutcome ?? "openai-permanent-failure");
    }

    private async Task<EnrichmentResult> SubmitAsync(DocumentAnalysisAttempt attempt, EnrichmentClaim claim,
        DocumentAnalysisInput input, Func<DocumentAnalysisAttempt, string, CancellationToken, Task<EnrichmentResult>> accept,
        CancellationToken token, ResponsesDestination? destination)
    {
        MobilityResponsesReply reply;
        try
        {
            reply = await responses.CreateAsync(attempt.Id, attempt.RequestJson, token, destination);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            using var dnsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await analyses.RecordFailureAsync(attempt.Id, "openai-dns-error", retryable: true, dnsTimeout.Token);
            return new EnrichmentResult("openai-dns-error", Retryable: true);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            using var unknownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await analyses.MarkUnknownAsync(attempt.Id, unknownTimeout.Token);
            token.ThrowIfCancellationRequested();
            return new EnrichmentResult("openai-outcome-unknown", Continuation: attempt.Id.ToString());
        }

        using var persistTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var persistToken = persistTimeout.Token;
        if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
        {
            const string outcome = "openai-access-rejected";
            await analyses.RecordFailureAsync(attempt.Id, outcome, retryable: true, persistToken);
            return new EnrichmentResult(outcome, TimeSpan.FromHours(1));
        }
        if (reply.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadRequest or
            HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            var throttled = reply.StatusCode == HttpStatusCode.TooManyRequests;
            var outcome = throttled ? "openai-rate-limited" : "openai-request-refused";
            await analyses.RecordFailureAsync(attempt.Id, outcome, throttled, persistToken);
            var delay = reply.RetryAfter.GetValueOrDefault() + TimeSpan.FromSeconds(Random.Shared.Next(1, 6));
            return new EnrichmentResult(outcome, throttled ? delay : null, Retryable: throttled);
        }
        if (reply.StatusCode != HttpStatusCode.OK)
        {
            await analyses.MarkUnknownAsync(attempt.Id, persistToken);
            return new EnrichmentResult("openai-outcome-unknown", Continuation: attempt.Id.ToString());
        }

        // Inspect only the accounting metadata before storing the complete response.
        string? remoteId = null;
        string? usageJson = null;
        decimal? cost = null;
        try
        {
            using var envelope = JsonDocument.Parse(reply.Json);
            var root = envelope.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    remoteId = id.GetString();
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    usageJson = usage.GetRawText();
                    cost = responses.Cost(usage, input.Model, destination);
                }
            }
        }
        catch (JsonException)
        {
            // A malformed envelope retains its raw body and full reservation.
        }
        var bindingActive = await analyses.RecordResponseAsync(attempt.Id, claim, input, reply.Json, remoteId, usageJson,
            cost, persistToken);
        return bindingActive ? await accept(attempt, reply.Json, token)
            : new EnrichmentResult("withdrawn");
    }

    internal static string? ReadCompletedText(string responseJson)
    {
        using var response = JsonDocument.Parse(responseJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = response.RootElement;
        if (!HasValue(root, "status", "completed") ||
            !root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement text = default;
        foreach (var item in output.EnumerateArray())
        {
            if (!HasValue(item, "type", "message"))
                continue;
            if (!HasValue(item, "role", "assistant") || !HasValue(item, "status", "completed") ||
                !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var part in content.EnumerateArray())
            {
                if (text.ValueKind != JsonValueKind.Undefined || !HasValue(part, "type", "output_text") ||
                    !part.TryGetProperty("text", out text) || text.ValueKind != JsonValueKind.String)
                    return null;
            }
        }

        return ReadString(text);
    }

    private static bool HasValue(JsonElement element, string property, string expected) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        ReadString(value) == expected;

    internal static string? ReadString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
