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
    internal const string VerbatimOrganizationContract = "senate-hearing-affiliations-v3";
    private const string UndatedPromptVersion = "3";
    private const string HearingOrganizationPromptVersion = "4";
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
    private const string VerbatimOrganizationPrompt = """

        Si le troisième paragraphe est en entier le nom de l’organisme, donne organization: null. Le nom sera copié
        directement depuis ce paragraphe. Si le paragraphe contient aussi autre chose, cite seulement le nom exact
        sous forme de texte. Ne corrige jamais une graphie de la source.

        Un terme générique qui décrit la fonction ou le secteur ne constitue pas un nom d'organisme. Si le texte rattache le titulaire à un organisme dans la même audition, prends son nom explicite. Le paragraphe de fonction ne peut servir de troisième repère que si le nom complet et exact de l'organisme y figure en entier comme seul texte, ce qui exclut un paragraphe qui identifie une personne ou une fonction. Dans un tel paragraphe de fonction, transcris le nom explicite s'il figure littéralement dans le passage, et conserve alors les deux repères de date et fonction.

        Si le nom complet se trouve dans un intertitre ou une ligne de délégation séparée de la même audition, cite ce paragraphe en troisième position. Utilise organization: null seulement si le paragraphe désigné contient exclusivement le nom de l'organisme et ne contient ni titulaire, ni date, ni rôle. Conserve sa graphie, même inhabituelle.
        """;
    private const string LiteralRolePrompt = """

        Relis le paragraphe de fonction avant de répondre. Le nom de la personne et la fonction doivent chacun être un passage continu de ce paragraphe. Copie les accents et les mots tels qu’ils figurent dans la source, y compris les parenthèses et les sigles.
        Quand la source donne plusieurs qualités à la suite pour une même personne et un même organisme, conserve leur libellé complet dans une seule fonction. Sépare les fonctions si le texte les attribue explicitement à des organismes distincts.
        """;
    private const string UndatedPrompt = """

        Donne une date et son repère uniquement si la source date explicitement cette audition ou table ronde.
        Sinon, donne hearing_on: null et mets null en première position dans paragraphs. Garde le repère du
        paragraphe de fonction en deuxième position et, si nécessaire, celui de l’organisme en troisième position.
        N’utilise ni la date de dépôt du rapport, ni une date d’emploi, ni la date d’une autre audition.
        """;
    private const string HearingOrganizationPrompt = """

        Dans une liste classée par organisme, l’intertitre du groupe indique le rattachement dans l’audition.
        Conserve cet organisme pour la fonction présentée sous cet intertitre. Un bureau, un département ou une unité
        dans l’intitulé précise la fonction. Un sigle entre parenthèses peut préciser le service dirigé. Ces précisions
        restent dans l’intitulé et ne remplacent pas le rattachement indiqué par la liste. Une rubrique générique ou
        l’intitulé d’une table ronde ne désigne pas un organisme. Si la source attribue une seconde responsabilité à
        la même personne dans un autre organisme nommé, cite cette seconde fonction et son organisme séparément.
        Les fonctions mentionnées uniquement pour un mandat passé ne décrivent pas la qualité à l’audition.
        """;
    private const string SchemaText = """
        {"type":"object","properties":{"affiliations":{"type":"array","items":{"type":"object",
          "properties":{"person":{"type":"string"},"organization":{"type":"string"},"role":{"type":"string"},
            "hearing_on":{"type":"string"},"paragraphs":{"type":"array","items":{"type":"integer"}}},
          "required":["person","organization","role","hearing_on","paragraphs"],"additionalProperties":false}}},
          "required":["affiliations"],"additionalProperties":false}
        """;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(SchemaText);
    private static readonly JsonElement VerbatimSchema = JsonSerializer.Deserialize<JsonElement>(SchemaText.Replace(
        "\"organization\":{\"type\":\"string\"}", "\"organization\":{\"type\":[\"string\",\"null\"]}", StringComparison.Ordinal));
    private static readonly JsonElement UndatedSchema = JsonSerializer.Deserialize<JsonElement>(VerbatimSchema.GetRawText()
        .Replace("\"hearing_on\":{\"type\":\"string\"}", "\"hearing_on\":{\"type\":[\"string\",\"null\"]}", StringComparison.Ordinal)
        .Replace("\"items\":{\"type\":\"integer\"}", "\"items\":{\"type\":[\"integer\",\"null\"]}", StringComparison.Ordinal));

    public string Kind => SenatHearingObservations.Source;

    internal SenateHearingAnalysisSelection? FindManualSelection(string selector) => FindSelection(selector, fromCatalogue: false);

    internal SenateHearingAnalysisSelection? FindCatalogueSelection(string selector) => FindSelection(selector, fromCatalogue: true);

    private SenateHearingAnalysisSelection? FindSelection(string selector, bool fromCatalogue) =>
        FindApproval(entry => entry["Selector"] == selector) is { } approval &&
            (!fromCatalogue || approval.Contract == VerbatimOrganizationContract)
            ? new SenateHearingAnalysisSelection(approval.Sha256, approval.Paragraphs) : null;

    internal async Task<SnapshotResult> QueueAsync(SenateHearingAnalysisDocument source, SenateHearingReport? report,
        CollectionLease? collectionLease, CancellationToken token)
    {
        var approval = FindApproval(entry => entry["Selector"] == source.Anchor.AbsolutePath);
        if (approval is null || (report is not null && approval.Contract != VerbatimOrganizationContract) ||
            source.Document.Sha256 != approval.Sha256 ||
            !approval.Paragraphs.SetEquals(source.Paragraphs.Select(paragraph => paragraph.Number)))
            return new SnapshotResult(null, 0, "transfer-pending", 0);

        var (prepared, outcome) = Prepare(approval, source);
        if (prepared is not null)
        {
            var capture = prepared.Contract == VerbatimOrganizationContract
                ? new SenateAnalysisCapture(report is null ? "manual" : "catalogue", report?.Url.AbsoluteUri ?? approval.Selector,
                    report?.ArchivedDeposit?.Session, CaptureOrigin(collectionLease)) : null;
            outcome = await analyses.QueueDocumentAsync(Kind, prepared.Source.Document, prepared.Aliases, prepared.Fingerprint,
                collectionLease, token, capture);
        }
        return new SnapshotResult(null, 0, outcome, 0);
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var approval = FindApproval(entry => entry["Selector"] is { } selector && Scope(selector) == claim.RequestKey);
        var capture = approval is { Contract: VerbatimOrganizationContract }
            ? await analyses.ReadSenateCaptureAsync(claim, token) : null;
        var (prepared, outcome) = approval is not null
            ? await PrepareAsync(approval, capture?.ArchiveSession, token) : (null, "transfer-pending");
        if (prepared is null)
            return claim.ResumeResponse ? new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged)
                : new EnrichmentResult(outcome, outcome == "transfer-pending" ? TimeSpan.FromDays(1) : null);

        var source = prepared.Source;
        var document = source.Document;
        var input = new DocumentAnalysisInput(Convert.ToHexStringLower(prepared.Fingerprint), prepared.Model,
            prepared.Contract, prepared.PromptVersion, prepared.SchemaVersion,
            null, source.DepositedOn, document.Url, document.Sha256, document.Version,
            MaySubmit: !string.IsNullOrWhiteSpace(project.ApiKey), InputDocumentId: claim.InputRevision,
            DocumentAliases: prepared.Aliases, DocumentaryInput: prepared.Fingerprint);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(prepared.Request),
            (attempt, response, cancellationToken) => PublishAsync(source, claim, input, attempt, response, capture, cancellationToken), token);
    }

    private bool CanTransfer => project.Region is "Europe" or "Global" &&
        project.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) == true;

    private async Task<(Prepared? Prepared, string Outcome)> PrepareAsync(Approval approval, string? archiveSession,
        CancellationToken token)
    {
        return CanTransfer && await senate.ReadForAnalysisAsync(approval.Selector, approval.Sha256, approval.Paragraphs,
            token, archiveSession) is { } source ? Prepare(approval, source) : (null, "transfer-pending");
    }

    private (Prepared? Prepared, string Outcome) Prepare(Approval approval, SenateHearingAnalysisDocument source)
    {
        if (!CanTransfer)
            return (null, "transfer-pending");
        var contract = approval.Contract;
        var document = source.Document with { Version = FormattableString.Invariant($"{contract}:{source.DepositedOn:yyyy-MM-dd}") };
        source = source with { Document = document };
        var sourceText = JsonSerializer.Serialize(new
        {
            source = new { document.Producer, document.Title, document.Url, document.License, source.DepositedOn },
            paragraphs = source.Paragraphs.Select(paragraph => new { paragraph = paragraph.Number, text = paragraph.Text })
        });
        var prompt = contract switch
        {
            VerbatimOrganizationContract => Prompt + OrganizationContextPrompt + VerbatimOrganizationPrompt,
            ContextContract => Prompt + OrganizationContextPrompt,
            _ => Prompt
        };
        var allowUndated = approval.PromptVersion is UndatedPromptVersion or HearingOrganizationPromptVersion;
        if (approval.PromptVersion != "1")
            prompt += LiteralRolePrompt;
        if (allowUndated)
            prompt += UndatedPrompt;
        if (approval.PromptVersion == HearingOrganizationPromptVersion)
            prompt += HearingOrganizationPrompt;
        var schema = allowUndated ? UndatedSchema
            : contract == VerbatimOrganizationContract ? VerbatimSchema : Schema;
        var request = responses.PrepareDocument(prompt, sourceText, "hearing_affiliations", schema, document.Producer, document.License,
            model: approval.Model);
        if (request is null)
            return (null, "input-too-large");

        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Contract = contract, document.Sha256, source.Cover, source.Anchor, approval.Reference,
            project.ProjectId, project.Region, Request = request.ComputeSha256()
        })));
        return (new Prepared(source, request, [document.Url, source.Cover.AbsoluteUri], fingerprint, contract,
            approval.Model, approval.PromptVersion, allowUndated ? "2" : "1"), "analysis-queued");
    }

    private async Task<EnrichmentResult> PublishAsync(SenateHearingAnalysisDocument source, EnrichmentClaim claim,
        DocumentAnalysisInput input, DocumentAnalysisAttempt attempt, string response, SenateAnalysisCapture? capture,
        CancellationToken token)
    {
        var snapshot = ReadResponseSnapshot(source, response, input.ContractVersion, input.SchemaVersion);
        if (snapshot is null)
            return new EnrichmentResult("openai-captured");

        var result = await snapshots.AcceptAnalysisPublicationAsync(snapshot, claim, input, attempt.Id, response, token, capture);
        return new EnrichmentResult(result.Outcome is "accepted" or "unchanged" ? "documented" : result.Outcome);
    }

    internal static ObservationSnapshot? ReadResponseSnapshot(SenateHearingAnalysisDocument source, string response,
        string contractVersion, string schemaVersion)
    {
        var allowUndated = contractVersion == VerbatimOrganizationContract && schemaVersion == "2";
        try
        {
            var text = DocumentResponsesRun.ReadCompletedText(response);
            var rows = text is not null ? JsonSerializer.Deserialize<Reading>(text)?.Affiliations : null;
            if (rows is not { Length: > 0 } || rows.Any(row => row is not
                { Person.Length: > 0, Role.Length: > 0, Paragraphs.Length: 2 or 3 } ||
                row.Paragraphs[1] is null ||
                (row.Paragraphs.Length == 3 && (contractVersion == Contract || row.Paragraphs[2] is null)) ||
                (row.Organization is null ? contractVersion != VerbatimOrganizationContract : row.Organization.Length == 0)))
                return null;
            // A witness can have a role without a stated organization. Only described affiliations reach the graph.
            var affiliations = rows.Where(row => !(allowUndated && row is { Organization: null, Paragraphs.Length: 2 }))
                .Select(row => new SenateHearingReading(row.Person, row.Organization, row.Role, row.HearingOn,
                    row.Paragraphs[0], row.Paragraphs[1]!.Value, row.Paragraphs.Length == 3 ? row.Paragraphs[2] : null))
                .ToArray();
            return affiliations.Length == 0 ? null : SenatHearingObservations.BuildAnalysisSnapshot(source, affiliations, allowUndated);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private Approval? FindApproval(Func<IConfigurationSection, bool> matches)
    {
        var entries = configuration.GetSection("Canonical:SenateReading:Authorizations").GetChildren().Where(matches).Take(2).ToArray();
        if (entries is not [var entry])
            return null;

        var model = entry["Model"] ?? MobilityResponsesClient.Model;
        if (model is not (MobilityResponsesClient.TerraModel or MobilityResponsesClient.Model) ||
            entry["Selector"] is not { } selector || !SenatHearingObservations.IsSupportedSelector(selector) ||
            entry["ApprovedSha256"] is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(entry["TransferAuthorization"]) || entry.GetSection("Paragraphs").Get<int[]>() is not { Length: > 0 } paragraphs ||
            paragraphs.Any(number => number < 1))
            return null;
        var contract = entry.GetValue<bool>("VerbatimOrganization") ? VerbatimOrganizationContract
            : entry.GetValue<bool>("OrganizationContext") ? ContextContract : Contract;
        var promptVersion = entry["PromptVersion"] ?? "1";
        if (promptVersion is not ("1" or "2" or UndatedPromptVersion or HearingOrganizationPromptVersion) ||
            (promptVersion != "1" && contract != VerbatimOrganizationContract))
            return null;

        return new Approval(selector, hash.ToLowerInvariant(), entry["TransferAuthorization"]!, paragraphs.ToHashSet(), contract,
            model, promptVersion);
    }

    private static string Scope(string selector) => $"{Path.GetFileName(Path.GetDirectoryName(selector))}:hearings";

    private static string CaptureOrigin(CollectionLease? lease) =>
        SnapshotStore.ExecutionOrigin(null, scheduled: lease is not null, operatorSelected: false);

    private sealed record Approval(string Selector, string Sha256, string Reference, IReadOnlySet<int> Paragraphs,
        string Contract, string Model, string PromptVersion);
    private sealed record Prepared(SenateHearingAnalysisDocument Source, OpenAiRequest Request, string[] Aliases, byte[] Fingerprint,
        string Contract, string Model, string PromptVersion, string SchemaVersion);
    private sealed record Reading([property: JsonPropertyName("affiliations")] Affiliation[] Affiliations);
    private sealed record Affiliation([property: JsonPropertyName("person")] string Person,
        [property: JsonPropertyName("organization"), JsonRequired] string? Organization, [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("hearing_on"), JsonRequired] DateOnly? HearingOn,
        [property: JsonPropertyName("paragraphs")] int?[] Paragraphs);
}
