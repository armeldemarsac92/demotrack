using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal sealed class MobilityReadingPilotRun(MobilityReadingPilot pilot, HatvpMobilityOpinionConnector connector,
    MobilityResponsesClient responses, DocumentAnalysisStore analyses, SnapshotStore snapshots)
{
    public const string RecoveryInputChanged = "openai-recovery-input-changed";

    public bool Matches(string requestKey) => pilot.Matches(requestKey);

    public async Task<EnrichmentResult> ObserveAsync(EthicsOpinionObservation opinion, EnrichmentClaim claim,
        long catalogueObservationId, CancellationToken token)
    {
        var (document, unavailable) = await connector.ReadDocumentAsync(opinion, token);
        if (unavailable is not null)
        {
            var withdrawal = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, unavailable);
            var result = await snapshots.AcceptEvidenceAsync(withdrawal, claim, catalogueObservationId, opinion.OpinionOn, token);
            return new EnrichmentResult(result.Outcome, claim.ResumeResponse ? null : TimeSpan.FromDays(7));
        }

        if (document is null || pilot.Authorize(document) is not { } approval)
            return claim.ResumeResponse ? new EnrichmentResult(RecoveryInputChanged)
                : new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));
        if (document.Pages.Any(string.IsNullOrWhiteSpace))
            return new EnrichmentResult(claim.ResumeResponse ? RecoveryInputChanged : "unreadable");

        var input = MobilityDocumentReading.BuildInput(document);
        var request = responses.Prepare(input);
        if (request is null)
            return new EnrichmentResult(claim.ResumeResponse ? RecoveryInputChanged : "input-too-large");

        var contract = "hatvp-mobility-observations-v" + MobilityDocumentReading.SchemaVersion;
        var reuseKey = Hash(JsonSerializer.Serialize(new { contract, approval, input, pilot.ProjectId, pilot.Region }));
        var documentVersion = FormattableString.Invariant($"{MobilityDocumentReading.DocumentVersionPrefix}{opinion.OpinionOn:yyyy-MM-dd}");
        var start = await analyses.BeginAsync(claim, new DocumentAnalysisInput(reuseKey, MobilityResponsesClient.Model,
            contract, MobilityDocumentReading.InstructionVersion, MobilityDocumentReading.SchemaVersion, request.PricingVersion,
            Hash(request.Json), request.Json, request.MaximumCostUsd, catalogueObservationId, opinion.OpinionOn,
            opinion.ReferenceUrl, document.Sha256, documentVersion, MaySubmit: !string.IsNullOrWhiteSpace(pilot.ApiKey)), token);

        switch (start.Kind)
        {
            case DocumentAnalysisStartKind.BudgetDeferred:
                return new EnrichmentResult(DocumentAnalysisStore.BudgetDeferredOutcome, AlreadySettled: true);
            case DocumentAnalysisStartKind.InProgress:
                return new EnrichmentResult("openai-in-progress", TimeSpan.FromMinutes(2));
            case DocumentAnalysisStartKind.Unknown:
                return new EnrichmentResult("openai-outcome-unknown", Continuation: start.Attempt?.Id.ToString());
            case DocumentAnalysisStartKind.TooExpensive:
                return new EnrichmentResult("openai-too-expensive");
            case DocumentAnalysisStartKind.NoProviderAccess:
                return new EnrichmentResult("openai-access-pending", TimeSpan.FromHours(1));
            case DocumentAnalysisStartKind.Withdrawn:
                return new EnrichmentResult("withdrawn");
            case DocumentAnalysisStartKind.RecoveryInputChanged:
                return new EnrichmentResult(RecoveryInputChanged);
            case DocumentAnalysisStartKind.Superseded:
                return new EnrichmentResult("superseded", claim.ResumeResponse ? null : TimeSpan.FromMinutes(1));
        }

        var attempt = start.Attempt ?? throw new InvalidOperationException("Tentative OpenAI absente.");
        var responseJson = attempt.ResponseJson;
        if (start.Kind == DocumentAnalysisStartKind.Submit)
        {
            var (body, failure) = await SubmitAsync(attempt, token);
            if (failure is not null)
                return failure;
            responseJson = body;
        }
        if (responseJson is null)
            return new EnrichmentResult(attempt.ValidationOutcome ?? "openai-permanent-failure");

        using var persistedRequest = JsonDocument.Parse(attempt.RequestJson);
        var persistedInput = persistedRequest.RootElement.GetProperty("input").GetString()!;
        var annotatedDocument = document with { Opinion = opinion with { NormalizedSubjectName = approval.HolderName } };
        var reading = MobilityDocumentReading.ReadPersisted(MobilityDocumentReading.ReadInput(annotatedDocument, persistedInput),
            responseJson, approval.PublicPassages);
        await analyses.RecordValidationAsync(attempt.Id, reading.Outcome, token, reading.Reason);
        if (reading.Snapshot is null)
            return new EnrichmentResult(reading.Outcome);

        var stored = await snapshots.AcceptEvidenceAsync(reading.Snapshot, claim, catalogueObservationId, opinion.OpinionOn,
            token, attempt.Id);
        return stored.Outcome switch
        {
            "accepted" or "unchanged" => new EnrichmentResult("documented", TimeSpan.FromDays(30)),
            "superseded" => new EnrichmentResult(stored.Outcome, claim.ResumeResponse ? null : TimeSpan.FromMinutes(1)),
            _ => new EnrichmentResult(stored.Outcome)
        };
    }

    private async Task<(string? Body, EnrichmentResult? Failure)> SubmitAsync(DocumentAnalysisAttempt attempt, CancellationToken token)
    {
        MobilityResponsesReply reply;
        try
        {
            reply = await responses.CreateAsync(attempt.Id, attempt.RequestJson, token);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            using var dnsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await analyses.RecordFailureAsync(attempt.Id, "openai-dns-error", retryable: true, dnsTimeout.Token);
            return (null, new EnrichmentResult("openai-dns-error", Retryable: true));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            using var unknownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await analyses.MarkUnknownAsync(attempt.Id, unknownTimeout.Token);
            token.ThrowIfCancellationRequested();
            return (null, new EnrichmentResult("openai-outcome-unknown", Continuation: attempt.Id.ToString()));
        }

        using var persistTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var persistToken = persistTimeout.Token;
        if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
        {
            const string outcome = "openai-access-rejected";
            await analyses.RecordFailureAsync(attempt.Id, outcome, retryable: true, persistToken);
            return (null, new EnrichmentResult(outcome));
        }
        if (reply.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadRequest or
            HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            var throttled = reply.StatusCode == HttpStatusCode.TooManyRequests;
            var outcome = throttled ? "openai-rate-limited" : "openai-request-refused";
            await analyses.RecordFailureAsync(attempt.Id, outcome, throttled, persistToken);
            var delay = reply.RetryAfter.GetValueOrDefault() + TimeSpan.FromSeconds(Random.Shared.Next(1, 6));
            return (null, new EnrichmentResult(outcome, throttled ? delay : null, Retryable: throttled));
        }
        if (reply.StatusCode != HttpStatusCode.OK)
        {
            await analyses.MarkUnknownAsync(attempt.Id, persistToken);
            return (null, new EnrichmentResult("openai-outcome-unknown", Continuation: attempt.Id.ToString()));
        }

        // The raw response is saved before any local interpretation or admission. A malformed envelope retains
        // its audit body and reservation because usage cannot be established.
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
                    cost = responses.Cost(usage);
                }
            }
        }
        catch (JsonException)
        {
            // Retain the response bytes and full reservation so local validation can report the malformed envelope.
        }
        await analyses.RecordResponseAsync(attempt.Id, reply.Json, remoteId, usageJson, cost, persistToken);
        return (reply.Json, null);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
