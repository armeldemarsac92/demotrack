using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal sealed class MobilityReadingPilotRun(MobilityReadingPilot pilot, HatvpMobilityOpinionConnector connector,
    MobilityResponsesClient responses, DocumentResponsesRun reading, SnapshotStore snapshots)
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
        return await reading.ReadAsync(claim, analysisInput, async (connection, transaction, cancellationToken) =>
            responses.Prepare(input, await PositionTypeCatalog.ReadAsync(connection, transaction, cancellationToken)),
            (attempt, responseJson, cancellationToken) =>
                StoreObservationsAsync(attempt, claim, analysisInput, document, approval, responseJson, cancellationToken), token);
    }

    private async Task<EnrichmentResult> StoreObservationsAsync(DocumentAnalysisAttempt attempt, EnrichmentClaim claim,
        DocumentAnalysisInput input, MobilityDocumentReadingDocument document, MobilityTransferApproval approval,
        string responseJson, CancellationToken token)
    {
        if ((attempt.ContractVersion is MobilityDocumentReading.ContractVersion or MobilityDocumentReading.PreviousQualifiedContract) &&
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
        var previousQualified = ReuseKey(MobilityDocumentReading.PreviousQualifiedContract, authorization.Approval,
            authorization.ExcerptInput, pilot.ProjectId, pilot.Region);
        if (authorization.FullDocument)
            return [previousQualified, ReuseKey(historical, authorization.Approval, MobilityDocumentReading.BuildInput(document),
                pilot.ProjectId, pilot.Region)];

        return
        [
            previousQualified,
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
