using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class SenateHearingAnalysisEnrichment(SenatHearingObservations senate, IConfiguration configuration,
    MobilityReadingPilot project, MobilityResponsesClient responses, DocumentResponsesRun reading,
    DocumentAnalysisStore analyses, SnapshotStore snapshots) : IEnrichmentProvider
{
    private const string Contract = "senate-hearing-affiliations-v1";
    private const string ContextContract = "senate-hearing-affiliations-v2";
    private const string Prompt = """
        Extrais les affiliations professionnelles attestées par les auditions ou tables rondes du Sénat.
        Transcris le titulaire sans civilité, l’organisme et l’intitulé de fonction exacts en français. Garde les guillemets,
        accents et mots des intitulés et ramène les espaces multiples et retours à la ligne à un seul espace.
        Une parenthèse de fin peut rattacher plusieurs participants au même organisme. Reproduis l’organisme sans les
        délimiteurs de la parenthèse. Un organisme explicitement nommé dans l’intitulé prime pour cette fonction.
        Une personne citée sans fonction explicite ne donne aucune affiliation. Ignore les contributions écrites.
        Donne la date d’audition ou de table ronde au format ISO, et aucune date d’emploi. Indique les deux numéros des
        paragraphes de date et de fonction dans cet ordre. Conserve l’ordre des personnes dans la source.
        """;
    private const string OrganizationContextPrompt = """

        Si l’organisme est seulement dans un autre paragraphe, par exemple un intertitre ou une ligne de délégation,
        cite-le exactement et donne son numéro en troisième position dans paragraphes. Garde les deux premiers numéros.
        Ne complète pas l’organisme d’une autre audition. Garde les fonctions exercées lors de l’audition.
        """;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"affiliations":{"type":"array","items":{"type":"object",
          "properties":{"person":{"type":"string"},"organization":{"type":"string"},"role":{"type":"string"},
            "hearing_on":{"type":"string"},"paragraphs":{"type":"array","items":{"type":"integer"}}},
          "required":["person","organization","role","hearing_on","paragraphs"],"additionalProperties":false}}},
          "required":["affiliations"],"additionalProperties":false}
        """);

    public string Kind => SenatHearingObservations.Source;

    public async Task<SnapshotResult?> QueueAsync(string selector, CollectionLease? collectionLease, CancellationToken token)
    {
        if (FindApproval(entry => entry["Selector"] == selector) is not { } approval)
            return null;
        var (prepared, outcome) = await PrepareAsync(approval, token);
        if (prepared is not null)
            outcome = await analyses.QueueSenateDocumentAsync(prepared.Source.Document, prepared.Aliases, prepared.Fingerprint,
                collectionLease, token);
        return new SnapshotResult(null, 0, outcome, 0);
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var approval = FindApproval(entry => entry["Selector"] is { } selector && Scope(selector) == claim.RequestKey);
        var (prepared, outcome) = approval is not null
            ? await PrepareAsync(approval, token) : (null, "transfer-pending");
        if (prepared is null)
            return claim.ResumeResponse ? new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged)
                : new EnrichmentResult(outcome, outcome == "transfer-pending" ? TimeSpan.FromDays(1) : null);

        var source = prepared.Source;
        var document = source.Document;
        var input = new DocumentAnalysisInput(Convert.ToHexStringLower(prepared.Fingerprint), MobilityResponsesClient.Model,
            prepared.Contract, "1", "1", null, source.DepositedOn, document.Url, document.Sha256, document.Version,
            MaySubmit: !string.IsNullOrWhiteSpace(project.ApiKey), InputDocumentId: claim.InputRevision,
            DocumentAliases: prepared.Aliases, DocumentaryInput: prepared.Fingerprint);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(prepared.Request),
            (attempt, response, cancellationToken) => PublishAsync(source, claim, input, attempt, response, cancellationToken), token);
    }

    private async Task<(Prepared? Prepared, string Outcome)> PrepareAsync(Approval approval, CancellationToken token)
    {
        if (project.Region is not ("Europe" or "Global") || project.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) != true ||
            await senate.ReadForAnalysisAsync(approval.Selector, approval.Sha256, approval.Paragraphs, token) is not { } source)
            return (null, "transfer-pending");

        var contract = approval.OrganizationContext ? ContextContract : Contract;
        var document = source.Document with { Version = FormattableString.Invariant($"{contract}:{source.DepositedOn:yyyy-MM-dd}") };
        source = source with { Document = document };
        var sourceText = JsonSerializer.Serialize(new
        {
            source = new { document.Producer, document.Title, document.Url, document.License, source.DepositedOn },
            paragraphs = source.Paragraphs.Select(paragraph => new { paragraph = paragraph.Number, text = paragraph.Text })
        });
        var prompt = approval.OrganizationContext ? Prompt + OrganizationContextPrompt : Prompt;
        var request = responses.PrepareDocument(prompt, sourceText, "hearing_affiliations", Schema, document.Producer, document.License);
        if (request is null)
            return (null, "input-too-large");

        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Contract = contract, document.Sha256, source.Cover, source.Anchor, approval.Reference,
            project.ProjectId, project.Region, Request = request.ComputeSha256()
        })));
        return (new Prepared(source, request, [document.Url, source.Cover.AbsoluteUri], fingerprint, contract), "analysis-queued");
    }

    private async Task<EnrichmentResult> PublishAsync(SenateHearingAnalysisDocument source, EnrichmentClaim claim,
        DocumentAnalysisInput input, DocumentAnalysisAttempt attempt, string response, CancellationToken token)
    {
        ObservationSnapshot? snapshot;
        try
        {
            var text = DocumentResponsesRun.ReadCompletedText(response);
            var rows = text is not null ? JsonSerializer.Deserialize<Reading>(text)?.Affiliations : null;
            if (rows is not { Length: > 0 } || rows.Any(row => row is not
                { Person.Length: > 0, Organization.Length: > 0, Role.Length: > 0, Paragraphs.Length: 2 or 3 }) ||
                (input.ContractVersion == Contract && rows.Any(row => row.Paragraphs.Length != 2)))
                return new EnrichmentResult("openai-captured");
            snapshot = SenatHearingObservations.BuildAnalysisSnapshot(source, rows.Select(row => new SenateHearingReading(
                row.Person, row.Organization, row.Role, row.HearingOn, row.Paragraphs[0], row.Paragraphs[1],
                row.Paragraphs.Length == 3 ? row.Paragraphs[2] : null)).ToArray());
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return new EnrichmentResult("openai-captured");
        }

        var result = await snapshots.AcceptAnalysisPublicationAsync(snapshot, claim, input, attempt.Id, response, token);
        return new EnrichmentResult(result.Outcome is "accepted" or "unchanged" ? "documented" : result.Outcome);
    }

    private Approval? FindApproval(Func<IConfigurationSection, bool> matches)
    {
        var entries = configuration.GetSection("Canonical:SenateReading:Authorizations").GetChildren().Where(matches).Take(2).ToArray();
        if (entries is not [var entry] || entry["Selector"] is not { } selector || !SenatHearingObservations.IsSupportedSelector(selector) ||
            entry["ApprovedSha256"] is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(entry["TransferAuthorization"]) || entry.GetSection("Paragraphs").Get<int[]>() is not { Length: > 0 } paragraphs ||
            paragraphs.Any(number => number < 1))
            return null;
        return new Approval(selector, hash.ToLowerInvariant(), entry["TransferAuthorization"]!, paragraphs.ToHashSet(),
            entry.GetValue<bool>("OrganizationContext"));
    }

    private static string Scope(string selector) => $"{Path.GetFileName(Path.GetDirectoryName(selector))}:hearings";

    private sealed record Approval(string Selector, string Sha256, string Reference, IReadOnlySet<int> Paragraphs, bool OrganizationContext);
    private sealed record Prepared(SenateHearingAnalysisDocument Source, OpenAiRequest Request, string[] Aliases, byte[] Fingerprint,
        string Contract);
    private sealed record Reading([property: JsonPropertyName("affiliations")] Affiliation[] Affiliations);
    private sealed record Affiliation([property: JsonPropertyName("person")] string Person,
        [property: JsonPropertyName("organization")] string Organization, [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("hearing_on")] DateOnly HearingOn, [property: JsonPropertyName("paragraphs")] int[] Paragraphs);
}
