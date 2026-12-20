using System.Security.Cryptography;
using System.Text.Json;
using System.Net;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class MobilityOpinionReading(NpgsqlDataSource dataSource, IHttpClientFactory clients,
    IConfiguration configuration, ILogger<MobilityOpinionReading>? logger = null)
{
    private readonly MobilityOpinionRepository _repository = new(dataSource);

    internal const string Readings = "Canonical:Mobility:Readings";
    internal const string Transfers = "Canonical:Mobility:Transfers";
    private const string Kind = HatvpMobilityOpinionEnrichment.Kind;
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    internal async Task<string> RunAsync(CancellationToken token)
    {
        var fallback = "idle";
        foreach (var section in configuration.GetSection(Readings).GetChildren())
        {
            if (ReadGrant(section) is not { } grant || FindGrant(grant.Id) != grant ||
                FindTransfer(grant) is not { } transfer)
                continue;
            try
            {
                var outcome = await ReadAsync(grant, transfer, token);
                if (outcome is "transfer-pending" or "input-pending" or "unverified")
                    fallback = outcome;
                else if (outcome != "idle")
                    return outcome;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is JsonException or InvalidDataException or HttpRequestException or TaskCanceledException)
            {
                logger?.LogWarning("Lecture de mobilité différée, {ErrorType}", error.GetType().Name);
                fallback = "reading-failed";
            }
        }
        return fallback;
    }

    private async Task<string> ReadAsync(Grant grant, DocumentTransfer transfer, CancellationToken token)
    {
        var entry = await _repository.CatalogueAsync(grant.Id, token);
        if (entry is null || !EthicsConnector.MobilityCategories.Contains(entry.Category) ||
            !Uri.TryCreate(entry.Url, UriKind.Absolute, out var url) || !HatvpMobilityOpinionConnector.IsOfficialPdf(url) ||
            grant.Id != $"ethics:{entry.Number}:{DocumentExtraction.Digest(url.AbsoluteUri)}")
            return "idle";
        bool Permitted() => FindGrant(grant.Id) == grant && FindTransfer(grant) == transfer;
        bool MayPublish() => Permitted() && transfer.MayPublish && grant.Approval is not null;

        var admission = new HatvpMobilityOpinionEnrichment(dataSource);
        var approval = grant.Approval is null ? null : JsonSerializer.Deserialize<MobilityApproval>(grant.Approval, Strict);
        if (approval is not null && (approval.DocumentSha256 != grant.Sha256 || approval.InputSha256 != grant.InputSha256))
            return "transfer-pending";
        var request = new MobilityReadingKey(grant.Id, grant.Sha256, grant.InputSha256, Fingerprint(grant, transfer));
        if (approval is not null && MayPublish() &&
            await CheckPublishedAsync(entry, request, url, MayPublish, token) is { } checkedOutcome)
            return checkedOutcome;

        // A retained catalogue entry can witness an existing publication only.
        if (entry.Revision != entry.LatestRevision || !await _repository.ScheduleAsync(entry, request, token))
            return "idle";
        var queue = new EnrichmentQueue(dataSource);
        var claim = await queue.ClaimAsync(Kind, token, grant.Id, archivedOnly: false);
        if (claim is null)
            return "idle";

        using var http = clients.CreateClient(EthicsConnector.Source);
        byte[] pdf;
        try
        {
            pdf = await HatvpMobilityOpinionConnector.CollectAsync(http, url, token);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return await Finish("document-unavailable");
        }
        if (Convert.ToHexStringLower(SHA256.HashData(pdf)) != grant.Sha256)
            return await Finish("document-changed");
        if (!Permitted())
            return await Finish("transfer-pending");

        if (claim.Continuation is null)
        {
            if (grant.Input is null || !TryInput(grant, entry, pdf, out var input))
                return await Finish("input-pending");
            if (!transfer.Online)
                return await Finish("transfer-pending");

            var luna = LunaResponses.Create(clients.CreateClient(nameof(LunaResponses)), configuration);
            var proposal = luna?.Destination == transfer.Destination && Permitted()
                ? luna.Prepare(MobilityReadingInstructions.Instructions, input, new DocumentNotice(entry.Producer, entry.License))
                : null;
            var identity = DocumentExtraction.Digest(JsonSerializer.Serialize(new
            {
                Contract = HatvpMobilityOpinionEnrichment.LunaContract,
                Model = LunaResponses.Model,
                Instructions = DocumentExtraction.Digest(MobilityReadingInstructions.Instructions),
                grant.InputSha256,
                grant.Sha256,
                transfer.Reference,
                transfer.Destination
            }));
            var store = new DocumentAnalysisStore(dataSource);
            var binding = new MobilityAnalysisBinding(entry.Id, grant.Sha256, entry.Version);
            var started = await store.BeginAsync(claim, new DocumentAnalysisInput(identity, LunaResponses.Model,
                HatvpMobilityOpinionEnrichment.LunaContract, "12", "10", Binding: binding), proposal, token);
            if (started is not { Kind: DocumentAnalysisStartKind.Submit or DocumentAnalysisStartKind.Reuse, Attempt: { } attempt })
                return started.Kind is DocumentAnalysisStartKind.NoProviderAccess or DocumentAnalysisStartKind.TooExpensive
                    ? await Finish("transfer-pending") : started.Kind.ToString();

            claim = claim with { Continuation = attempt.Id.ToString() };
            if (started.Kind == DocumentAnalysisStartKind.Submit)
            {
                if (await binding.SubmitAsync(dataSource, claim, attempt, store, luna!, Permitted, token) is { } refusal)
                    return refusal;
            }
        }

        var capture = await admission.ReadArchivedAsync(claim, grant.Sha256, token);
        if (capture is null || DocumentExtraction.Digest(capture.Analysis.Input.GetRawText()) != grant.InputSha256 ||
            !HatvpMobilityOpinionConnector.Matches(pdf, grant.Sha256, capture.Analysis.Input))
            return await Finish("unverified");
        if (!MayPublish() || approval is null)
            return await Finish("read-only");

        var published = await admission.AcceptAsync(claim, approval, capture, pdf, token, MayPublish);
        return published?.Outcome ?? await Finish("unverified");

        async Task<string> Finish(string outcome)
        {
            await using var db = dataSource.CreateConnection();
            var next = outcome switch
            {
                "document-unavailable" or "document-changed" => DateTimeOffset.UtcNow.AddDays(1),
                "transfer-pending" or "input-pending" => DateTimeOffset.UtcNow.AddMinutes(15),
                _ => (DateTimeOffset?)null
            };
            await EnrichmentQueue.FinishAsync(db, null, claim, outcome, next, false, token);
            return outcome;
        }
    }

    // Keep an admitted opinion available only while its independently approved
    // bytes are still served. A temporary provider omission can be repaired.
    private async Task<string?> CheckPublishedAsync(MobilityCatalogueEntry entry, MobilityReadingKey request, Uri url,
        Func<bool> permitted, CancellationToken token)
    {
        var check = await _repository.FindPublicationAsync(entry, request, token);
        if (check is null)
            return null;
        if (!check.Due)
            return check.SameReading || !check.Available ? "idle" : null;

        bool available;
        using var http = clients.CreateClient(EthicsConnector.Source);
        try
        {
            var pdf = await HatvpMobilityOpinionConnector.CollectAsync(http, url, token);
            available = Convert.ToHexStringLower(SHA256.HashData(pdf)) == request.Sha256;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            available = false;
        }

        if (!await _repository.RecordAvailabilityAsync(entry, request, check, available, permitted, token))
            return "superseded";
        return !available ? "document-unavailable" : check.SameReading ? "unchanged" : null;
    }

    private DocumentTransfer? FindTransfer(Grant grant) =>
        DocumentTransfer.Find(configuration, Transfers, grant.Id, grant.Sha256, publication: true);

    private Grant? FindGrant(string id) =>
        configuration.GetSection(Readings).GetChildren().Where(section => section["Id"] == id).Take(2).ToArray()
            is [var section] ? ReadGrant(section) : null;

    private static Grant? ReadGrant(IConfigurationSection section)
    {
        if (section["Id"] is not { Length: > 0 } id || section["Sha256"] is not { Length: 64 } sha ||
            section["InputSha256"] is not { Length: 64 } input || !sha.All(char.IsAsciiHexDigit) ||
            !input.All(char.IsAsciiHexDigit) || section.GetChildren().Any(child =>
                child.Key is not ("Id" or "Sha256" or "InputSha256" or "Input" or "Approval")))
            return null;
        return new Grant(id, sha, input, section["Input"], section["Approval"]);
    }

    private static bool TryInput(Grant grant, MobilityCatalogueEntry entry, byte[] pdf, out string input)
    {
        input = grant.Input ?? "";
        if (DocumentExtraction.Digest(input) != grant.InputSha256)
            return false;
        try
        {
            var json = JsonElement.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return MobilityAdmission.MatchesInput(json, entry.Producer, entry.Number, entry.Day, entry.Category) &&
                HatvpMobilityOpinionConnector.Matches(pdf, grant.Sha256, json);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record Grant(string Id, string Sha256, string InputSha256, string? Input, string? Approval)
    {
        public override string ToString() => nameof(Grant);
    }

    private static byte[] Fingerprint(Grant grant, DocumentTransfer transfer) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            grant.Sha256,
            grant.InputSha256,
            grant.Approval,
            transfer.Reference,
            transfer.Destination,
            transfer.MayPublish
        }));
}
