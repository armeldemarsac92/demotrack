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
            if (ReadGrant(section) is not { } grant || FindGrant(configuration, grant.Id) != grant ||
                FindTransfer(configuration, grant) is not { } transfer)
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
        bool Permitted() => FindGrant(configuration, grant.Id) == grant && FindTransfer(configuration, grant) == transfer;
        bool MayPublish() => Permitted() && transfer.MayPublish && (grant.Approval is not null || grant.Attestation is not null);

        var admission = new HatvpMobilityOpinionEnrichment(dataSource);
        var approval = grant.Approval is null ? null : JsonSerializer.Deserialize<MobilityApproval>(grant.Approval, Strict);
        if (approval is not null && (approval.DocumentSha256 != grant.Sha256 || approval.InputSha256 != grant.InputSha256))
            return "transfer-pending";
        var permission = grant.Attestation is null ? null : JsonSerializer.Deserialize<MobilityAttestationPermission>(grant.Attestation, Strict);
        if (grant.Attestation is not null && permission is not { Valid: true })
            return "transfer-pending";
        var request = new MobilityReadingKey(grant.Id, grant.Sha256, grant.InputSha256, Fingerprint(grant, transfer), permission is not null);
        if (MayPublish() &&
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

        if (permission is not null)
            return await ReadAttestedAsync(permission);

        if (claim.Continuation is null)
        {
            if (grant.Input is null || !TryInput(grant, entry, pdf, out var input))
                return await Finish("input-pending");
            var identity = Identity(grant, transfer, entry.Producer, entry.License,
                HatvpMobilityOpinionEnrichment.LunaContract, MobilityReadingInstructions.Instructions);
            if (await StartReading(input, HatvpMobilityOpinionEnrichment.LunaContract,
                MobilityReadingInstructions.Instructions, "12", identity, Permitted) is { } refusal)
                return refusal;
        }

        var capture = await admission.ReadArchivedAsync(claim, grant.Sha256, token);
        if (capture is null || DocumentExtraction.Digest(capture.Analysis.Input.GetRawText()) != grant.InputSha256 ||
            !HatvpMobilityOpinionConnector.Matches(pdf, grant.Sha256, capture.Analysis.Input))
            return await Finish("unverified");
        if (!MayPublish() || approval is null)
            return await Finish("read-only");

        var published = await admission.AcceptAsync(claim, approval, capture, pdf, token, MayPublish);
        return published?.Outcome ?? await Finish("unverified");

        async Task<string> ReadAttestedAsync(MobilityAttestationPermission permission)
        {
            if (!MayPublish())
                return await Finish("read-only");
            if (!TryInput(grant, entry, pdf, out var input) ||
                !MobilityAdmission.MatchesPermission(JsonElement.Parse(input), permission))
                return await Finish("input-pending");

            var firstKey = Identity(grant, transfer, entry.Producer, entry.License,
                MobilityReadingInstructions.FirstContract, MobilityReadingInstructions.FirstInstructions);
            var secondKey = Identity(grant, transfer, entry.Producer, entry.License,
                MobilityReadingInstructions.AttestationContract, MobilityReadingInstructions.AttestationInstructions);
            if (claim.Continuation is null && await StartReading(input, MobilityReadingInstructions.FirstContract,
                MobilityReadingInstructions.FirstInstructions, "13", firstKey, MayPublish) is { } firstRefusal)
                return firstRefusal;
            var capture = await admission.ReadArchivedAsync(claim, grant.Sha256, token);
            if (!Matches(capture))
                return await Finish("unverified");
            if (capture!.Contract == MobilityReadingInstructions.FirstContract && capture.ReuseKey == firstKey)
            {
                // The second request contains the document only. The first receipt remains bound
                // to this generation, including when the second reservation is deferred.
                if (!await _repository.AdvanceAsync(claim, token))
                    return "superseded";
                claim = claim with { Continuation = null };
                if (await StartReading(input, MobilityReadingInstructions.AttestationContract,
                    MobilityReadingInstructions.AttestationInstructions, "14", secondKey, MayPublish) is { } secondRefusal)
                    return secondRefusal;
                capture = await admission.ReadArchivedAsync(claim, grant.Sha256, token);
            }
            if (!Matches(capture) || capture!.Contract != MobilityReadingInstructions.AttestationContract ||
                capture.ReuseKey != secondKey || !MayPublish())
                return await Finish("unverified");
            var accepted = await admission.AcceptAttestedAsync(claim, capture, pdf, permission, firstKey, token, MayPublish);
            return accepted?.Outcome ?? await Finish("unverified");

            bool Matches(HatvpMobilityOpinionEnrichment.Capture? capture) => capture is not null &&
                capture.Analysis.Input.GetRawText() == input;
        }

        async Task<string?> StartReading(string input, string contract, string instructions, string prompt, string identity,
            Func<bool> permitted)
        {
            using var client = transfer.Online ? clients.CreateClient(nameof(LunaResponses)) : null;
            var luna = client is null ? null : LunaResponses.Create(client, configuration);
            var proposal = luna?.Destination == transfer.Destination && permitted()
                ? luna.Prepare(instructions, input, new DocumentNotice(entry.Producer, entry.License)) : null;
            var store = new DocumentAnalysisStore(dataSource);
            var binding = new MobilityAnalysisBinding(entry.Id, grant.Sha256, entry.Version);
            var started = await store.BeginAsync(claim, new DocumentAnalysisInput(identity, LunaResponses.Model,
                contract, prompt, "10", Binding: binding), proposal, token);
            if (started is { Kind: DocumentAnalysisStartKind.Reuse, Attempt: { } attempt })
            {
                claim = claim with { Continuation = attempt.Id.ToString() };
                return null;
            }
            return started.Kind switch
            {
                DocumentAnalysisStartKind.BatchPending => "openai-batch",
                DocumentAnalysisStartKind.NoProviderAccess or DocumentAnalysisStartKind.TooExpensive => await Finish("transfer-pending"),
                _ => started.Kind.ToString()
            };
        }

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

        // A new release scope must pass admission before it can restore a missing document.
        if (available && !check.SameReading)
            return null;
        if (!await _repository.RecordAvailabilityAsync(entry, request, check, available, permitted, token))
            return "superseded";
        return available ? "unchanged" : "document-unavailable";
    }

    private static DocumentTransfer? FindTransfer(IConfiguration configuration, Grant grant) =>
        DocumentTransfer.Find(configuration, Transfers, grant.Id, grant.Sha256, publication: true);

    private static Grant? FindGrant(IConfiguration configuration, string id) =>
        configuration.GetSection(Readings).GetChildren().Where(section => section["Id"] == id).Take(2).ToArray()
            is [var section] ? ReadGrant(section) : null;

    private static Grant? ReadGrant(IConfigurationSection section)
    {
        if (section["Id"] is not { Length: > 0 } id || section["Sha256"] is not { Length: 64 } sha ||
            section["InputSha256"] is not { Length: 64 } input || !sha.All(char.IsAsciiHexDigit) ||
            !input.All(char.IsAsciiHexDigit) || section.GetChildren().Any(child =>
                child.Key is not ("Id" or "Sha256" or "InputSha256" or "Input" or "Approval" or "Attestation")) ||
            section["Approval"] is not null && section["Attestation"] is not null)
            return null;
        return new Grant(id, sha, input, section["Input"], section["Approval"], section["Attestation"]);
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

    private sealed record Grant(string Id, string Sha256, string InputSha256, string? Input, string? Approval, string? Attestation)
    {
        public override string ToString() => nameof(Grant);
    }

    internal static bool AllowsBatchAttempt(IConfiguration configuration, MobilityAnalysisBinding.BatchAttempt attempt)
    {
        if (FindGrant(configuration, attempt.RequestKey) is not { } grant || grant.Sha256 != attempt.Sha256 ||
            FindTransfer(configuration, grant) is not { Online: true } transfer || transfer.Destination != attempt.Destination ||
            !Fingerprint(grant, transfer).SequenceEqual(attempt.Fingerprint) ||
            grant.Input is not { } input || DocumentExtraction.Digest(input) != grant.InputSha256)
            return false;

        var request = JsonElement.Parse(attempt.Request, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (!ArchivedDocumentAnalysis.HasValue(request, "input", input) ||
            !ArchivedDocumentAnalysis.HasValue(request, "model", LunaResponses.Model))
            return false;
        var instructions = attempt.Contract switch
        {
            HatvpMobilityOpinionEnrichment.LunaContract when grant.Attestation is null => MobilityReadingInstructions.Instructions,
            MobilityReadingInstructions.FirstContract when grant.Attestation is not null => MobilityReadingInstructions.FirstInstructions,
            MobilityReadingInstructions.AttestationContract when grant.Attestation is not null => MobilityReadingInstructions.AttestationInstructions,
            _ => null
        };
        if (instructions is null || !ArchivedDocumentAnalysis.HasValue(request, "instructions", instructions) ||
            attempt.ReuseKey != Identity(grant, transfer, attempt.Producer, attempt.License, attempt.Contract, instructions))
            return false;
        if (grant.Attestation is null)
            return grant.Approval is null || JsonSerializer.Deserialize<MobilityApproval>(grant.Approval, Strict) is { } approval &&
                approval.DocumentSha256 == grant.Sha256 && approval.InputSha256 == grant.InputSha256;

        return transfer.MayPublish &&
            JsonSerializer.Deserialize<MobilityAttestationPermission>(grant.Attestation, Strict) is { Valid: true } permission &&
            MobilityAdmission.MatchesPermission(JsonElement.Parse(input), permission) &&
            (attempt.Contract != MobilityReadingInstructions.AttestationContract ||
             attempt.FirstKeys.Contains(Identity(grant, transfer, attempt.Producer, attempt.License,
                 MobilityReadingInstructions.FirstContract, MobilityReadingInstructions.FirstInstructions)));
    }

    private static string Identity(Grant grant, DocumentTransfer transfer, string producer, string license,
        string contract, string instructions) => DocumentExtraction.Digest(contract == HatvpMobilityOpinionEnrichment.LunaContract
        ? JsonSerializer.Serialize(new
        {
            Contract = contract,
            Model = LunaResponses.Model,
            Instructions = DocumentExtraction.Digest(instructions),
            grant.InputSha256,
            grant.Sha256,
            transfer.Reference,
            transfer.Destination
        }) : JsonSerializer.Serialize(new
        {
            Contract = contract,
            Model = LunaResponses.Model,
            Instructions = DocumentExtraction.Digest(instructions),
            grant.Id,
            Producer = producer,
            License = license,
            grant.InputSha256,
            grant.Sha256,
            transfer.Reference,
            transfer.Destination
        }));

    private static byte[] Fingerprint(Grant grant, DocumentTransfer transfer) =>
        grant.Attestation is not null ? SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            grant.Sha256,
            grant.InputSha256,
            grant.Attestation,
            MobilityReadingInstructions.FirstContract,
            MobilityReadingInstructions.AttestationContract,
            FirstInstructions = DocumentExtraction.Digest(MobilityReadingInstructions.FirstInstructions),
            AttestationInstructions = DocumentExtraction.Digest(MobilityReadingInstructions.AttestationInstructions),
            transfer.Reference,
            transfer.Destination,
            transfer.MayPublish
        })) : SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            grant.Sha256,
            grant.InputSha256,
            grant.Approval,
            transfer.Reference,
            transfer.Destination,
            transfer.MayPublish
        }));
}
