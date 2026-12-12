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
    public const string CapturedOutcome = "openai-captured";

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

        if (document is not null && document.Pages.All(string.IsNullOrWhiteSpace))
            return new EnrichmentResult(claim.ResumeResponse ? RecoveryInputChanged : "unreadable");

        if (document is null || pilot.Authorize(document) is not { } authorization)
            return claim.ResumeResponse ? new EnrichmentResult(RecoveryInputChanged)
                : new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));
        var (approval, input, _) = authorization;
        var reuseKey = ReuseKey(MobilityDocumentReading.ContractVersion, approval, input, pilot.ProjectId, pilot.Region);
        var documentVersion = FormattableString.Invariant($"{MobilityDocumentReading.DocumentVersionPrefix}{opinion.OpinionOn:yyyy-MM-dd}");
        var analysisInput = new DocumentAnalysisInput(reuseKey, MobilityResponsesClient.Model,
            MobilityDocumentReading.ContractVersion, MobilityDocumentReading.InstructionVersion, MobilityDocumentReading.SchemaVersion,
            catalogueObservationId, opinion.OpinionOn,
            opinion.ReferenceUrl, document.Sha256, documentVersion,
            MaySubmit: !string.IsNullOrWhiteSpace(pilot.ApiKey),
            RecoveryReuseKeys: claim.ResumeResponse ? HistoricalReuseKeys(authorization, document) : null);
        var start = await analyses.BeginAsync(claim, analysisInput, async (connection, transaction, cancellationToken) =>
            responses.Prepare(input, await PositionTypeCatalog.ReadAsync(connection, transaction, cancellationToken)), token);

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
            case DocumentAnalysisStartKind.InputTooLarge:
                return new EnrichmentResult("input-too-large");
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
        if (start.Kind == DocumentAnalysisStartKind.Submit)
            return await SubmitAsync(attempt, claim, analysisInput, document, approval, token);

        return attempt.ResponseJson is { } responseJson
            ? await StoreObservationsAsync(attempt, claim, analysisInput, document, approval, responseJson, token)
            : new EnrichmentResult(attempt.FailureOutcome ?? "openai-permanent-failure");
    }

    private async Task<EnrichmentResult> SubmitAsync(DocumentAnalysisAttempt attempt, EnrichmentClaim claim,
        DocumentAnalysisInput input, MobilityDocumentReadingDocument document, MobilityTransferApproval approval, CancellationToken token)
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
            return new EnrichmentResult(outcome);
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
                    cost = responses.Cost(usage);
                }
            }
        }
        catch (JsonException)
        {
            // A malformed envelope retains its raw body and full reservation.
        }
        var bindingActive = await analyses.RecordResponseAsync(attempt.Id, claim, input, reply.Json, remoteId, usageJson,
            cost, persistToken);
        return bindingActive ? await StoreObservationsAsync(attempt, claim, input, document, approval, reply.Json, token)
            : new EnrichmentResult("withdrawn");
    }

    private async Task<EnrichmentResult> StoreObservationsAsync(DocumentAnalysisAttempt attempt, EnrichmentClaim claim,
        DocumentAnalysisInput input, MobilityDocumentReadingDocument document, MobilityTransferApproval approval,
        string responseJson, CancellationToken token)
    {
        if (attempt.ContractVersion == MobilityDocumentReading.ContractVersion &&
            MobilityDocumentReading.BuildPublication(document, responseJson, attempt.Id, attempt.RequestJson, approval) is { } publication)
        {
            var admitted = await snapshots.AcceptAnalysisPublicationAsync(publication, claim, input, attempt.Id, responseJson, token);
            if (admitted.Outcome != "preserved-current-edition")
                return admitted.Outcome is "accepted" or "unchanged"
                    ? new EnrichmentResult("documented", TimeSpan.FromDays(30))
                    : PublicationOutcome(admitted);
        }

        if (MobilityDocumentReading.BuildProposal(document, responseJson, attempt.Id, attempt.RequestJson) is not { } proposal)
            return new EnrichmentResult(CapturedOutcome, TimeSpan.FromDays(30));

        var result = await snapshots.AcceptAnalysisProposalAsync(proposal, claim, input, attempt.Id, responseJson, token);
        return result.Outcome is "accepted" or "unchanged"
            ? new EnrichmentResult(CapturedOutcome, TimeSpan.FromDays(30))
            : PublicationOutcome(result);

        EnrichmentResult PublicationOutcome(SnapshotResult stored) =>
            new(stored.Outcome, stored.Outcome == "superseded" && !claim.ResumeResponse ? TimeSpan.FromMinutes(1) : null);
    }

    private string[] HistoricalReuseKeys(MobilityAuthorizedTransfer authorization, MobilityDocumentReadingDocument document)
    {
        const string historical = "hatvp-mobility-observations-v4";
        const string excerpt = historical + "-excerpt";
        if (authorization.FullDocument)
            return [ReuseKey(historical, authorization.Approval, MobilityDocumentReading.BuildInput(document),
                pilot.ProjectId, pilot.Region)];

        return
        [
            ReuseKey(excerpt, authorization.Approval, authorization.ExcerptInput, pilot.ProjectId, pilot.Region),
            ReuseKey(excerpt + "-p7", authorization.Approval, authorization.ExcerptInput, pilot.ProjectId, pilot.Region)
        ];
    }

    internal static string ReuseKey(string contract, MobilityTransferApproval approval, string input, string? projectId, string? region)
    {
        var identity = JsonSerializer.Serialize(new { contract, approval, input, ProjectId = projectId, Region = region });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
}
