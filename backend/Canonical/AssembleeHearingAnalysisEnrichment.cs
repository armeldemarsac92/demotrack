using System.Security.Cryptography;
using Dapper;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeHearingAnalysisEnrichment(AssembleeHearingConnector hearings, IConfiguration configuration,
    MobilityResponsesClient responses, DocumentResponsesRun reading,
    DocumentAnalysisStore analyses, SnapshotStore snapshots, NpgsqlDataSource dataSource) : IEnrichmentProvider
{
    internal const string Contract = "assembly-hearing-responses-v1";
    private const string Model = MobilityResponsesClient.TerraModel;
    private const string Instructions = """
        Extrais les affiliations professionnelles attestées dans cette annexe d’auditions de l’Assemblée nationale. Une ligne d’une personne entendue permet d’attribuer une fonction si elle relie le titulaire, l’intitulé et un organisme déterminé. Ne transforme ni une citation ni une contribution écrite en audition.

        Transcris le nom de la personne sans civilité, et l’intitulé de fonction tels qu’écrits. Garde les accents, apostrophes, capitales et guillemets. Ignore les puces et la ponctuation séparatrice. Ne fusionne pas deux fonctions distinctes dans un intitulé.

        L’organisme est celui qui emploie la personne pour cette fonction, tel qu’indiqué dans la même ligne ou dans l’intertitre dont elle dépend. Un organisme explicitement nommé pour cette fonction prime sur l’intertitre de la délégation. Un service interne dans le titre peut faire partie de l’intitulé. Indique le libellé de l’organisme mot pour mot, hormis les marques d’appel de note, deux-points et guillemets extérieurs. Un titre commun à plusieurs organismes ne suffit pas à choisir entre eux.

        Donne dans paragraph le numéro de la ligne qui porte le nom et la fonction. Donne dans organization_paragraph le numéro du paragraphe qui porte le libellé de l’organisme, y compris si c’est le même. Conserve l’ordre des lignes. N’utilise que l’annexe fournie. Ne donne aucune date d’emploi ou d’audition déduite d'une publication.
        """;
    private const string SchemaText = """
        {"type":"object","properties":{"affiliations":{"type":"array","items":{"type":"object",
          "properties":{"person":{"type":"string"},"role":{"type":"string"},"organization":{"type":"string"},
            "paragraph":{"type":"integer"},"organization_paragraph":{"type":"integer"}},
          "required":["person","role","organization","paragraph","organization_paragraph"],"additionalProperties":false}}},
          "required":["affiliations"],"additionalProperties":false}
        """;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(SchemaText);
    private IConfigurationSection Authorizations => configuration.GetSection("Canonical:AssemblyReading:Authorizations");

    public string Kind => AssembleeHearingConnector.Source;

    internal async Task<SnapshotResult?> QueueAsync(AssembleeHearingReport report, CollectionLease? lease,
        CancellationToken token)
    {
        var entries = Entries(report.Key);
        if (entries.Length == 0)
            return null;

        var approval = FindApproval(entries);
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured || approval is null)
            return new SnapshotResult(null, 0, "transfer-pending", 0);

        var captured = await hearings.ReadForAnalysisAsync(report, approval.Sha256, approval.Sections, token);
        if (!Matches(captured, approval))
        {
            await analyses.InvalidateCaptureAsync(Kind,
                AssembleeHearingObservations.ReadDocument(captured.Report, captured.Document, Contract), lease, token);
            return new SnapshotResult(null, 0, "transfer-pending", 0);
        }
        if (Prepare(captured, approval, destination) is not { } prepared)
            return new SnapshotResult(null, 0, "input-too-large", 0);

        var result = await analyses.QueueDocumentAsync(Kind, prepared.Document, [prepared.Document.Url], prepared.Fingerprint,
            lease, token, analysisInput: JsonSerializer.Serialize(captured));
        return new SnapshotResult(null, 0, result, 0);
    }

    internal async Task<PublishedHearingMatch?> ReadPublishedMatchAsync(AssembleeHearingReport report,
        ProfessionalAffiliationSearchLead lead, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<PublishedHearingMatch>(new CommandDefinition("""
            SELECT @key AS "Scope", (SELECT EXISTS (
                SELECT FROM ingestion.public_observation AS observed
                JOIN ingestion.position_observation AS position ON position.observation_id = observed.id
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
                    (position.batch_id, position.person_key)
                JOIN LATERAL ingestion.public_observation_by_id(person.observation_id) AS person_proof ON true
                WHERE observed.batch_id = batch.id AND person.normalized_name = @fullName
                  AND position.affiliation_identity_role = 'mention'
                  AND coalesce(position.affiliation_hearing_on, position.source_published_on, observed.observed_on) > @after
            )
            FROM knowledge.scope_projection AS current
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (current.source, current.scope, current.revision)
            WHERE (current.source, current.scope) = (@kind, @key)) AS "MentionsLead"
            WHERE @authorized OR EXISTS (
                SELECT FROM knowledge.enrichment_request WHERE (kind, request_key) = (@kind, @key)
            )
            """, new
        {
            key = report.Key, kind = Kind, authorized = Entries(report.Key).Length != 0,
            fullName = ObservationNames.Normalize($"{lead.GivenName} {lead.FamilyName}"), after = lead.AfterOn
        }, cancellationToken: token));
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var approval = FindApproval(Entries(claim.RequestKey));
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured || approval is null)
            return Pending(claim);

        var stored = await analyses.ReadCapturedInputAsync(claim, token);
        if (stored is null)
            return new EnrichmentResult("superseded");
        if (stored.Payload is null)
            return new EnrichmentResult("withdrawn");

        var captured = JsonSerializer.Deserialize<AssembleeHearingAnalysisInput>(stored.Payload);
        if (captured is null || captured.Report.Key != claim.RequestKey || !Matches(captured, approval) ||
            Prepare(captured, approval, destination) is not { } prepared)
            return Pending(claim);

        var document = prepared.Document;
        var input = new DocumentAnalysisInput(Convert.ToHexStringLower(prepared.Fingerprint), Model, Contract, "1", "1",
            null, captured.Report.DepositDate, document.Url, document.Sha256, document.Version,
            MaySubmit: !string.IsNullOrWhiteSpace(destination.Key), InputDocumentId: claim.InputRevision,
            DocumentAliases: [document.Url], DocumentaryInput: prepared.Fingerprint);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(prepared.Request),
            (attempt, response, cancellationToken) => PublishAsync(captured, claim, input, attempt.Id, response, cancellationToken),
            token, destination, () => destination == responses.CaptureDestination() && IsAuthorized(captured, input));
    }

    private static EnrichmentResult Pending(EnrichmentClaim claim) => claim.ResumeResponse
        ? new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged)
        : new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

    private static bool Matches(AssembleeHearingAnalysisInput captured, Approval approval)
    {
        var paragraphs = captured.Paragraphs;
        if (captured.Document.Sha256 != approval.Sha256 ||
            paragraphs.Length != approval.Sections.Sum(section => section.Paragraphs.Count + (section.Lists?.Count ?? 0)) ||
            paragraphs.Select(paragraph => paragraph.Number).Distinct().Count() != paragraphs.Length)
            return false;

        if (approval.Sections is [var single] && !approval.IncludesLists)
            return single.Paragraphs.SetEquals(paragraphs.Select(paragraph => paragraph.Number)) &&
                paragraphs.All(paragraph => paragraph is { SectionAnchor: null, NumberInSection: null, IsList: false } &&
                    paragraph.Locator.StartsWith($"{captured.Report.Key}#{single.Anchor} / annexe ", StringComparison.Ordinal));

        return approval.Sections.All(section =>
        {
            var group = paragraphs.Where(paragraph => paragraph.SectionAnchor == section.Anchor).ToArray();
            var lists = group.Where(paragraph => paragraph.IsList).Select(paragraph => paragraph.NumberInSection ?? 0);
            return section.Paragraphs.SetEquals(group.Where(paragraph => !paragraph.IsList)
                    .Select(paragraph => paragraph.NumberInSection ?? 0)) &&
                (section.Lists?.SetEquals(lists) ?? !lists.Any()) &&
                group.All(paragraph => paragraph.Locator.StartsWith(
                    $"{captured.Report.Key}#{section.Anchor} / annexe ", StringComparison.Ordinal));
        });
    }

    private Prepared? Prepare(AssembleeHearingAnalysisInput captured, Approval approval, ResponsesDestination destination)
    {
        var document = AssembleeHearingObservations.ReadDocument(captured.Report, captured.Document, Contract);
        var single = approval.Sections.Length == 1;
        var input = JsonSerializer.Serialize(new
        {
            paragraphs = captured.Paragraphs.Select(paragraph => new ReadingParagraph(paragraph.Number, paragraph.Text,
                paragraph.SectionAnchor, paragraph.IsList ? "list_heading" : null))
        });
        var instructions = single ? Instructions : Instructions
            .Replace("cette annexe d’auditions", "ces annexes d’auditions", StringComparison.Ordinal)
            .Replace("N’utilise que l’annexe fournie.",
                "Les champs section identifient les annexes. Une fonction et son organisme doivent être prouvés dans la même section.",
                StringComparison.Ordinal);
        var attribution = "Conditions de réutilisation : https://www.assemblee-nationale.fr/dyn/info-site";
        if (approval.IncludesLists)
        {
            instructions += "\n\nLes blocs list_heading sont des intertitres. Cite leur numéro dans organization_paragraph lorsque le bloc nomme l’organisme de la fonction. Ne les utilise pas comme preuve d’un nom ou d’une fonction.";
            attribution = FormattableString.Invariant(
                $"Licence ouverte (https://data.assemblee-nationale.fr/licence-ouverte-open-licence) ; source {document.Url} ; publication {document.PublishedOn:yyyy-MM-dd}.");
        }
        var request = responses.PrepareDocument(instructions, input, "assembly_hearing_affiliations", Schema, document.Producer,
            attribution, model: Model, destination: destination);
        if (request is null)
            return null;

        object anchor = single ? approval.Sections[0].Anchor : approval.Sections.Select(section => section.Anchor).ToArray();
        object edition = new
        {
            Contract, document.ExternalId, document.Url, document.Sha256, document.Title, document.PublishedOn,
            captured.Report.DepositDate, approval.Reference, Anchor = anchor,
            destination.Project, destination.Region, Request = request.ComputeSha256()
        };
        if (approval.IncludesLists)
            edition = new { Request = edition, Locators = captured.Paragraphs.Select(paragraph => paragraph.Locator) };
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(edition));
        return new Prepared(document with { Version = $"{Contract}:{Convert.ToHexStringLower(fingerprint)}" },
            request, fingerprint);
    }

    private bool IsAuthorized(AssembleeHearingAnalysisInput captured, DocumentAnalysisInput input)
    {
        var approval = FindApproval(Entries(captured.Report.Key));
        var destination = responses.CaptureDestination();
        return destination.IsConfigured && approval is not null && Matches(captured, approval) &&
            Prepare(captured, approval, destination)?.Document.Version == input.DocumentVersion;
    }

    private async Task<EnrichmentResult> PublishAsync(AssembleeHearingAnalysisInput captured, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string response, CancellationToken token)
    {
        if (!IsAuthorized(captured, input))
            return Pending(claim);

        Affiliation[]? rows;
        try
        {
            var text = DocumentResponsesRun.ReadCompletedText(response);
            rows = text is not null ? JsonSerializer.Deserialize<Reading>(text)?.Affiliations : null;
        }
        catch (JsonException)
        {
            return new EnrichmentResult("openai-captured");
        }
        if (rows is not { Length: > 0 })
            return new EnrichmentResult("openai-captured");

        var paragraphs = captured.Paragraphs.ToDictionary(paragraph => paragraph.Number);
        var affiliations = new List<AssembleeHearingAffiliation>(rows.Length);
        foreach (var row in rows)
        {
            if (row is not { Person.Length: > 0, Role.Length: > 0, Organization.Length: > 0 } ||
                !paragraphs.TryGetValue(row.Paragraph, out var proof) ||
                !paragraphs.TryGetValue(row.OrganizationParagraph, out var organization) ||
                proof.IsList ||
                proof.SectionAnchor != organization.SectionAnchor ||
                row.OrganizationParagraph > row.Paragraph ||
                !proof.Text.Contains(row.Person, StringComparison.Ordinal) ||
                !proof.Text.Contains(row.Role, StringComparison.Ordinal) ||
                !organization.Text.Contains(row.Organization, StringComparison.Ordinal))
                return new EnrichmentResult("openai-captured");

            var locator = proof.Locator;
            if (row.OrganizationParagraph != row.Paragraph)
                locator = organization.IsList
                    ? FormattableString.Invariant($"{locator} / organisme dans la liste {organization.NumberInSection}")
                    : FormattableString.Invariant($"{locator} / organisme au paragraphe {organization.NumberInSection ?? row.OrganizationParagraph}");
            affiliations.Add(new AssembleeHearingAffiliation(row.Organization, row.Person, row.Role, locator, proof.Text));
        }

        var snapshot = AssembleeHearingObservations.BuildSnapshot(new(captured.Report, captured.Document, affiliations), input.DocumentVersion);
        var published = await snapshots.AcceptAnalysisPublicationAsync(snapshot, claim, input, attemptId, response, token);
        return new EnrichmentResult(published.Outcome is "accepted" or "unchanged" ? "documented" : published.Outcome);
    }

    private IConfigurationSection[] Entries(string key) =>
        Authorizations.GetChildren().Where(entry => entry["Report"] == key).Take(2).ToArray();

    private static Approval? FindApproval(IConfigurationSection[] entries)
    {
        if (entries is not [var entry] || entry["ApprovedSha256"] is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            entry["TransferAuthorization"] is not { } reference || string.IsNullOrWhiteSpace(reference))
            return null;

        var fields = entry.GetChildren().ToDictionary(field => field.Key, StringComparer.OrdinalIgnoreCase);
        if (!fields.TryGetValue("Sections", out var configuredSections))
            return ReadSelection(entry) is { } single ? new Approval(hash.ToLowerInvariant(), reference, [single]) : null;

        if (configuredSections.Value is not null || fields.ContainsKey("Anchor") || fields.ContainsKey("Paragraphs") ||
            fields.ContainsKey("Lists"))
            return null;

        var sections = new SortedDictionary<string, AssembleeHearingSelection>(StringComparer.Ordinal);
        foreach (var section in configuredSections.GetChildren())
            if (ReadSelection(section) is not { } selection || !sections.TryAdd(selection.Anchor, selection))
                return null;

        return sections.Count > 0 ? new Approval(hash.ToLowerInvariant(), reference, sections.Values.ToArray()) : null;
    }

    private static AssembleeHearingSelection? ReadSelection(IConfigurationSection section)
    {
        var anchor = section["Anchor"];
        var paragraphs = ReadNumbers(section.GetSection("Paragraphs"));
        var lists = ReadNumbers(section.GetSection("Lists"));
        return !string.IsNullOrWhiteSpace(anchor) && paragraphs is { Count: > 0 } && lists is not null
            ? new(anchor, paragraphs, lists.Count > 0 ? lists : null) : null;
    }

    private static HashSet<int>? ReadNumbers(IConfigurationSection setting)
    {
        if (setting.Value is not null)
            return null;

        var numbers = new HashSet<int>();
        foreach (var item in setting.GetChildren())
        {
            if (!int.TryParse(item.Value, out var number) || number < 1)
                return null;
            numbers.Add(number);
        }
        return numbers;
    }

    private sealed record Approval(string Sha256, string Reference, AssembleeHearingSelection[] Sections)
    {
        public bool IncludesLists => Sections.Any(section => section.Lists is { Count: > 0 });
    }
    private sealed record Prepared(ObservationDocument Document, OpenAiRequest Request, byte[] Fingerprint);
    private sealed record ReadingParagraph([property: JsonPropertyName("paragraph")] int Number,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("section"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Section,
        [property: JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind);
    private sealed record Reading([property: JsonPropertyName("affiliations")] Affiliation[] Affiliations);
    private sealed record Affiliation([property: JsonPropertyName("person")] string Person,
        [property: JsonPropertyName("role")] string Role, [property: JsonPropertyName("organization")] string Organization,
        [property: JsonPropertyName("paragraph")] int Paragraph, [property: JsonPropertyName("organization_paragraph")] int OrganizationParagraph);
}
