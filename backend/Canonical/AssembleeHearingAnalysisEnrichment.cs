using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeHearingAnalysisEnrichment(AssembleeHearingConnector hearings, IConfiguration configuration,
    MobilityResponsesClient responses, DocumentResponsesRun reading,
    DocumentAnalysisStore analyses, SnapshotStore snapshots, NpgsqlDataSource dataSource) : IEnrichmentProvider
{
    internal const string Contract = "assembly-hearing-responses-v1";
    private const string Instructions = """
        Extrais les affiliations professionnelles attestées dans cette annexe d’auditions de l’Assemblée nationale. Une ligne d’une personne entendue permet d’attribuer une fonction si elle relie le titulaire, l’intitulé et un organisme déterminé. Ne transforme ni une citation ni une contribution écrite en audition.

        Transcris le nom de la personne sans civilité, et l’intitulé de fonction tels qu’écrits. Garde les accents, apostrophes, capitales et guillemets. Ignore les puces et la ponctuation séparatrice. Ne fusionne pas deux fonctions distinctes dans un intitulé.

        L’organisme est celui qui emploie la personne pour cette fonction, tel qu’indiqué dans la même ligne ou dans l’intertitre dont elle dépend. Un organisme explicitement nommé pour cette fonction prime sur l’intertitre de la délégation. Un service interne dans le titre peut faire partie de l’intitulé. Indique le libellé de l’organisme mot pour mot, hormis les marques d’appel de note, deux-points et guillemets extérieurs. Un titre commun à plusieurs organismes ne suffit pas à choisir entre eux.

        Donne dans paragraph le numéro de la ligne qui porte le nom et la fonction. Donne dans organization_paragraph le numéro du paragraphe qui porte le libellé de l’organisme, y compris si c’est le même. Conserve l’ordre des lignes. N’utilise que l’annexe fournie. Ne donne aucune date d’emploi ou d’audition déduite d'une publication.
        """;
    private const string RefinedAttribution = """
        Un intertitre nommant un organisme peut établir l’affiliation lorsque la ligne en dépend clairement. Une rubrique d’audition commune ou une fédération professionnelle ne suffit pas à attribuer un employeur. Si une fonction précise son propre organisme, rattache-la à celui-ci, y compris quand il est introduit par « de », « du », « au » ou « chez ». Quand la ligne et l’intertitre désignent clairement le même organisme, cite le libellé complet et le repère de l’intertitre.

        Un service, un bureau ou un pôle interne précise l’intitulé de fonction. Garde cette précision dans role et cite l’organisme dont il dépend quand l’annexe l’établit. Une mission, un secteur ou un bénéficiaire ne constitue pas un organisme. Quand un complément final désigne seulement l’employeur, sépare-le de l’intitulé. Transcris toujours un intitulé contigu. Écarte les modalités de séance, les rôles propres à l’audition et les grades qui accompagnent un poste sans constituer un autre emploi.

        Si deux fonctions sont exercées auprès d’organismes différents, attribue chaque fonction séparément à l’organisme que précise son propre libellé. Une apposition hiérarchique décrivant le même poste reste dans un seul intitulé. Une fonction répétée sous un sigle ou une autre forme du même organisme donne une seule affiliation. En cas d’attribution incertaine entre plusieurs organismes, abstiens-toi pour la fonction concernée.
        """;
    private const string AffiliationContinuity = """
        Applique les précisions suivantes à l’ensemble de l’annexe.
        Chaque fonction a son propre organisme. Dans « président du groupe B et responsable de l’activité auprès de A », le groupe B et A sont les organismes respectifs des deux fonctions. Ne rattache pas le premier titre à A pour la seule raison qu’il figure sous un intertitre A. Un intitulé ne suffit pas à considérer une organisation nommée comme un service interne d’une autre.
        Lorsqu’un intertitre nomme un seul organisme et que la personne n’en mentionne aucun autre, cet intertitre établit l’affiliation. L’affiliation explicite d’une autre personne sous cet intertitre ne se transmet pas. Une rubrique commune à plusieurs directions locales ne permet pas de choisir l’une d’elles. Lorsqu’une délégation fait partie d’un organisme dont le sigle est explicitement repris dans la fonction, cite le sigle littéral de la ligne.
        Conserve les précisions contiguës d’un intitulé qui décrivent une mission ou un service interne. Sépare deux fonctions qui peuvent être exercées indépendamment, même auprès du même organisme. Recopie exactement la casse, les accents et les mots des passages cités.
        Rends une seule ligne lorsque la personne, la fonction et l’organisme sont les mêmes. Si plusieurs passages nomment cette personne et la même fonction et que l’organisme est établi pour ces passages, cite le dernier paragraphe qui atteste la fonction et le paragraphe qui nomme son organisme.
        """;
    private const string DistinctDuties = """
        Si la ligne juxtapose « chef de l’unité X, adjoint au chef du pôle Y », le commandement de X et le rôle d’adjoint de Y désignent deux responsabilités. Rends deux intitulés contigus, même si les deux fonctions relèvent du même organisme. Dans chaque intitulé, garde le nom du service interne.
        Quand le même poste de direction est attribué à deux personnes dans un même bloc, vérifie si chaque rattachement est établi. Par exemple, « présidente et vice-présidente du conseil X » sous la rubrique Y établit la vice-présidence du conseil X. Si un autre nom dans le même bloc occupe explicitement la présidence de Y, la première ligne n’établit pas à elle seule une seconde présidence de Y.
        Relis avant de conclure : chaque valeur role, person et organization doit apparaître caractère pour caractère dans son passage, avec sa casse et ses signes diacritiques exacts, même lorsque la typographie du document varie.
        """;
    private const string VisitAndRoleBoundaries = """
        Dans un titre de rencontre, distingue le nom de l’organisme de la personne, le lieu et le sujet de la rencontre. Un complément « sur le thème de », « au sujet de » ou « à l’occasion de » décrit la rencontre et ne fait pas partie du nom de l’organisme.
        Garde dans role le secteur couvert, la zone géographique et les antennes dont le poste est chargé. Si ôter le nom de l’organisme ferait perdre une précision de l’intitulé, garde l’expression contiguë qui porte cette précision.
        Dans une ligne de délégation qui réunit plusieurs personnes, attribue à chaque personne seulement l’organisme que le texte établit pour elle. Une fonction biographique peut établir une affiliation sans attester une rencontre distincte avec cet organisme.
        Écarte les fonctions exercées en tant que parent d’élève et la simple qualité de membre ou d’adhérent sans responsabilité attestée.
        Garde le grade ou la qualité de conseiller dans l’intitulé contigu lorsque la ligne le donne avec un poste de direction et ne les présente pas comme deux postes distincts.
        """;
    private const string SchemaText = """
        {"type":"object","properties":{"affiliations":{"type":"array","items":{"type":"object",
          "properties":{"person":{"type":"string"},"role":{"type":"string"},"organization":{"type":"string"},
            "paragraph":{"type":"integer"},"organization_paragraph":{"type":"integer"}},
          "required":["person","role","organization","paragraph","organization_paragraph"],"additionalProperties":false}}},
          "required":["affiliations"],"additionalProperties":false}
        """;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(SchemaText);
    private static readonly JsonElement SchemaWithDateNote = WithDateNote();
    private IConfigurationSection Authorizations => configuration.GetSection("Canonical:AssemblyReading:Authorizations");

    public string Kind => AssembleeHearingConnector.Source;

    internal async Task<SnapshotResult> QueueAsync(AssembleeHearingReport report, CollectionLease? lease,
        CancellationToken token, EnrichmentClaim? claim = null)
    {
        var approval = FindApproval(Entries(report.Key));
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured || approval is null)
        {
            if (await snapshots.ReadAssemblyAnalysisEditionAsync(report, token) is { } existing)
                return existing;
            return await QueueForApprovalAsync(new(report, await hearings.ReadDocumentAsync(report, token), []), lease, token, claim);
        }

        var captured = await hearings.ReadForAnalysisAsync(report, approval.Sha256, approval.Sections, token);
        if (!Matches(captured, approval))
            return await QueueForApprovalAsync(captured with { Paragraphs = [] }, lease, token, claim);
        if (Prepare(captured, approval, destination) is not { } prepared)
        {
            var staged = await QueueForApprovalAsync(captured with { Paragraphs = [] }, lease, token, claim);
            return staged.Outcome is "withdrawn" or "superseded" ? staged : staged with { Outcome = "input-too-large" };
        }

        return await QueueCaptureAsync(captured, prepared.Document, prepared.Fingerprint, lease, token, claim);
    }

    private Task<SnapshotResult> QueueForApprovalAsync(AssembleeHearingAnalysisInput captured, CollectionLease? lease,
        CancellationToken token, EnrichmentClaim? claim)
    {
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { captured.Report, captured.Document.Sha256 }));
        var document = AssembleeHearingObservations.ReadDocument(captured.Report, captured.Document,
            $"{Contract}:awaiting-authorization:{Convert.ToHexStringLower(fingerprint)}");
        return QueueCaptureAsync(captured, document, fingerprint, lease, token, claim);
    }

    private async Task<SnapshotResult> QueueCaptureAsync(AssembleeHearingAnalysisInput captured, ObservationDocument document,
        byte[] fingerprint, CollectionLease? lease, CancellationToken token, EnrichmentClaim? claim)
    {
        var result = await analyses.QueueDocumentAsync(Kind, document, [document.Url], fingerprint,
            lease, token, analysisInput: JsonSerializer.Serialize(captured), claim: claim);
        return new SnapshotResult(null, 0, result, 0);
    }

    internal async Task<PublishedHearingMatch> ReadPublishedMatchAsync(AssembleeHearingReport report,
        ProfessionalAffiliationSearchLead lead, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<PublishedHearingMatch>(new CommandDefinition("""
            SELECT @key AS "Scope", CASE WHEN EXISTS (
                SELECT FROM ingestion.public_observation AS observed
                JOIN ingestion.position_observation AS position ON position.observation_id = observed.id
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
                    (position.batch_id, position.person_key)
                JOIN LATERAL ingestion.public_observation_by_id(person.observation_id) AS person_proof ON true
                WHERE observed.batch_id = batch.id AND person.normalized_name = @fullName
                  AND position.affiliation_identity_role = 'mention'
                  AND coalesce(position.affiliation_hearing_on, position.source_published_on, observed.observed_on) > @after
            ) THEN true WHEN EXISTS (
                SELECT FROM knowledge.document_analysis_binding AS binding
                WHERE binding.admitted_batch_id = batch.id AND (binding.kind, binding.request_key) = (@kind, @key)
                  AND binding.withdrawn_at IS NULL
            ) THEN false END AS "MentionsLead"
            FROM knowledge.scope_projection AS current
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (current.source, current.scope, current.revision)
            WHERE (current.source, current.scope) = (@kind, @key)
            """, new
        {
            key = report.Key,
            kind = Kind,
            fullName = ObservationNames.Normalize($"{lead.GivenName} {lead.FamilyName}"),
            after = lead.AfterOn
        }, cancellationToken: token)) ?? new PublishedHearingMatch(report.Key, null);
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var stored = await analyses.ReadCapturedInputAsync(claim, token);
        if (stored is null)
            return new EnrichmentResult("superseded");
        if (stored.Payload is null)
            return new EnrichmentResult("withdrawn");

        var approval = FindApproval(Entries(claim.RequestKey));
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured || approval is null)
            return Pending(claim);

        var captured = JsonSerializer.Deserialize<AssembleeHearingAnalysisInput>(stored.Payload);
        if (captured is null || captured.Report.Key != claim.RequestKey)
            return Pending(claim);
        if (captured.Paragraphs.Length == 0)
        {
            return (await QueueAsync(captured.Report, null, token, claim)).Outcome switch
            {
                "analysis-queued" or "superseded" => new EnrichmentResult("superseded"),
                "withdrawn" => new EnrichmentResult("withdrawn"),
                _ => Pending(claim)
            };
        }
        if (!Matches(captured, approval) ||
            Prepare(captured, approval, destination) is not { } prepared)
            return Pending(claim);

        var document = prepared.Document;
        var input = new DocumentAnalysisInput(prepared.ReuseKey, approval.Model, Contract,
            approval.PromptVersion, approval.IncludesNotes ? "2" : "1",
            null, captured.Report.DepositDate, document.Url, document.Sha256, document.Version,
            MaySubmit: !string.IsNullOrWhiteSpace(destination.Key), InputDocumentId: claim.InputRevision,
            DocumentAliases: [document.Url], DocumentaryInput: prepared.Fingerprint);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(prepared.Request),
            (attempt, response, cancellationToken) => PublishAsync(captured, claim, input, attempt.Id, response, approval, cancellationToken),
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
                MatchesNotes(paragraphs, single.Notes) &&
                paragraphs.All(paragraph => paragraph is { SectionAnchor: null, NumberInSection: null, IsList: false } &&
                    paragraph.Locator.StartsWith($"{captured.Report.Key}#{single.Anchor} / annexe ", StringComparison.Ordinal));

        return approval.Sections.All(section =>
        {
            var group = paragraphs.Where(paragraph => paragraph.SectionAnchor == section.Anchor).ToArray();
            var lists = group.Where(paragraph => paragraph.IsList).Select(paragraph => paragraph.NumberInSection ?? 0);
            return section.Paragraphs.SetEquals(group.Where(paragraph => !paragraph.IsList)
                    .Select(paragraph => paragraph.NumberInSection ?? 0)) &&
                (section.Lists?.SetEquals(lists) ?? !lists.Any()) &&
                MatchesNotes(group, section.Notes) &&
                group.All(paragraph => paragraph.Locator.StartsWith(
                    $"{captured.Report.Key}#{section.Anchor} / annexe ", StringComparison.Ordinal));
        });
    }

    private static bool MatchesNotes(IEnumerable<AssembleeHearingParagraph> paragraphs, IReadOnlySet<string>? approved)
    {
        var notes = paragraphs.SelectMany(paragraph => paragraph.Notes ?? []).Select(note => note.Anchor);
        return approved?.SetEquals(notes) ?? !notes.Any();
    }

    private Prepared? Prepare(AssembleeHearingAnalysisInput captured, Approval approval, ResponsesDestination destination)
    {
        var document = AssembleeHearingObservations.ReadDocument(captured.Report, captured.Document, Contract);
        var single = approval.Sections.Length == 1;
        var input = JsonSerializer.Serialize(new
        {
            paragraphs = captured.Paragraphs.Select(paragraph => new ReadingParagraph(paragraph.Number, paragraph.Text,
                paragraph.SectionAnchor, paragraph.IsListEntry ? "list_entry" : paragraph.IsList ? "list_heading" : null,
                paragraph.Notes?.Select(note => new ReadingNote(note.Anchor, note.Text)).ToArray()))
        });
        var instructions = single ? Instructions : Instructions
            .Replace("cette annexe d’auditions", "ces annexes d’auditions", StringComparison.Ordinal)
            .Replace("N’utilise que l’annexe fournie.",
                "Les champs section identifient les annexes. Une fonction et son organisme doivent être prouvés dans la même section.",
                StringComparison.Ordinal);
        if (approval.PromptVersion is "2" or "3")
            instructions += "\n\nSi la fonction indique une affectation en disant « au », « à la », « chez » ou « auprès de » suivi d’un organisme ou service nommé, cite ce libellé dans organization et le paragraphe de la personne dans organization_paragraph, même pour un sigle. Un intertitre de délégation ne remplace jamais cette affectation explicite. Une population suivie ou un domaine thématique ne constitue pas un organisme. Donne une seule affiliation quand un intitulé et une précision hiérarchique en apposition décrivent le même poste ; transcris alors l’intitulé contigu complet.";
        if (approval.PromptVersion == "3")
        {
            instructions = instructions.Replace("tel qu’indiqué dans la même ligne ou dans l’intertitre dont elle dépend.",
                "seulement si un passage attribue explicitement cette fonction à la personne dans cet organisme. Une rubrique de délégation atteste seulement la présence à l’audition.", StringComparison.Ordinal);
            instructions += "\n\nAbstiens-toi si le lien entre la fonction et l’organisme repose seulement sur une rubrique. Une qualité de fondateur sans nouvelle fonction explicite ne suffit pas. Sépare l’intitulé de son complément d’employeur. Lorsque le libellé cité dans organization apparaît à la fin de la ligne comme complément d’affiliation, transcris dans role l’intitulé qui précède ce complément. Ainsi, dans « responsable de la communication du groupe Alpha », role est « responsable de la communication » et organization est « groupe Alpha ». Conserve les mots qui précisent la mission ou l’unité de la personne quand ils désignent autre chose que l’organisme cité dans organization.";
        }
        if (approval.PromptVersion is "4" or "5" or "6" or "7")
            instructions += "\n\n" + RefinedAttribution;
        var attribution = "Conditions de réutilisation : https://www.assemblee-nationale.fr/dyn/info-site";
        if (approval.IncludesLists)
        {
            instructions += "\n\nLes blocs list_heading sont des intertitres. Cite leur numéro dans organization_paragraph lorsque le bloc nomme l’organisme de la fonction. Ne les utilise pas comme preuve d’un nom ou d’une fonction.";
            attribution = FormattableString.Invariant(
                $"Licence ouverte (https://data.assemblee-nationale.fr/licence-ouverte-open-licence) ; source {document.Url} ; publication {document.PublishedOn:yyyy-MM-dd}.");
        }
        if (captured.Paragraphs.Any(paragraph => paragraph.IsListEntry))
            instructions += "\n\nLes blocs list_entry sont des entrées de liste qui peuvent porter un nom, une fonction ou un organisme. Applique-leur les mêmes règles de preuve qu’aux paragraphes.";
        if (approval.IncludesNotes)
            instructions += "\n\nSi une note liée au paragraphe situe explicitement le début ou la fin de cette fonction, transcris son identifiant dans date_note. Renseigne null lorsque cette fonction n’a pas de note qui en précise les dates.";
        if (approval.PromptVersion is "5" or "6" or "7")
            instructions += "\n" + AffiliationContinuity;
        if (approval.PromptVersion is "6" or "7")
            instructions += "\n" + DistinctDuties;
        if (approval.PromptVersion == "7")
            instructions += "\n\n" + VisitAndRoleBoundaries;
        var schema = approval.IncludesNotes ? SchemaWithDateNote : Schema;
        var request = responses.PrepareDocument(instructions, input, "assembly_hearing_affiliations", schema, document.Producer,
            attribution, model: approval.Model, destination: destination);
        if (request is null)
            return null;

        object anchor = single ? approval.Sections[0].Anchor : approval.Sections.Select(section => section.Anchor).ToArray();
        object edition = new
        {
            Contract,
            document.ExternalId,
            document.Url,
            document.Sha256,
            document.Title,
            document.PublishedOn,
            captured.Report.DepositDate,
            approval.Reference,
            Anchor = anchor,
            destination.Project,
            destination.Region,
            Request = request.ComputeSha256()
        };
        if (approval.IncludesLists)
            edition = new { Request = edition, Locators = captured.Paragraphs.Select(paragraph => paragraph.Locator) };
        var analysisFingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(edition));
        var fingerprint = approval switch
        {
            { Retirements: { } retirements } => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Request = edition, approval.Corrections, Retirements = retirements })),
            { Corrections: { } corrections } => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Request = edition, Corrections = corrections })),
            _ => analysisFingerprint
        };
        return new Prepared(document with { Version = $"{Contract}:{Convert.ToHexStringLower(fingerprint)}" },
            request, fingerprint, Convert.ToHexStringLower(analysisFingerprint));
    }

    private bool IsAuthorized(AssembleeHearingAnalysisInput captured, DocumentAnalysisInput input)
    {
        var approval = FindApproval(Entries(captured.Report.Key));
        var destination = responses.CaptureDestination();
        return destination.IsConfigured && approval is not null && Matches(captured, approval) &&
            Prepare(captured, approval, destination)?.Document.Version == input.DocumentVersion;
    }

    private async Task<EnrichmentResult> PublishAsync(AssembleeHearingAnalysisInput captured, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string response, Approval approval, CancellationToken token)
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
        if (rows is null || (rows.Length == 0 && approval.Retirements is not { Length: > 0 }))
            return new EnrichmentResult("openai-captured");

        var paragraphs = captured.Paragraphs.ToDictionary(paragraph => paragraph.Number);
        var affiliations = new List<AssembleeHearingAffiliation>(rows.Length);
        foreach (var row in rows)
        {
            if (row is not { Person.Length: > 0, Role.Length: > 0, Organization.Length: > 0 } ||
                !paragraphs.TryGetValue(row.Paragraph, out var proof) ||
                !paragraphs.TryGetValue(row.OrganizationParagraph, out var organization) ||
                proof is { IsList: true, IsListEntry: false } ||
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
            DateOnly? from = null;
            DateOnly? to = null;
            if (row.DateNote is { } citation)
            {
                if (FindNote(proof.Notes, citation) is not { } note)
                    return new EnrichmentResult("openai-captured");
                from = ReadNoteDate(note.Text, "À compter du ");
                to = ReadNoteDate(note.Text, "Jusqu'au ");
                locator += $" / note {note.Anchor}";
            }
            affiliations.Add(new AssembleeHearingAffiliation(row.Organization, row.Person, row.Role, locator, proof.Text, from, to));
        }

        var result = new AssembleeHearingReportRead(captured.Report, captured.Document, affiliations);
        IReadOnlyDictionary<string, string>? previousPositionKeys = null;
        if (approval.Corrections is { } corrections)
        {
            previousPositionKeys = AssembleeHearingObservations.MatchCorrections(result, corrections);
            if (previousPositionKeys is null)
                return new EnrichmentResult("openai-captured");
        }
        if (approval.Retirements is { } retirements &&
            !AssembleeHearingObservations.MatchRetirements(result, retirements, previousPositionKeys))
            return new EnrichmentResult("openai-captured");

        var duplicatePositionKeys = AssembleeHearingObservations.DuplicatePositionKeys(result);
        var snapshot = AssembleeHearingObservations.BuildSnapshot(result, input.DocumentVersion, previousPositionKeys,
            approval.Retirements);
        var published = await snapshots.AcceptAnalysisPublicationAsync(snapshot, claim, input, attemptId, response, token,
            assemblyRetirements: approval.Retirements, duplicateAssemblyPositionKeys: duplicatePositionKeys);
        return new EnrichmentResult(published.Outcome is "accepted" or "unchanged" ? "documented" : published.Outcome);
    }

    private static AssembleeHearingNote? FindNote(AssembleeHearingNote[]? notes, string citation)
    {
        if (notes?.FirstOrDefault(note => note.Anchor == citation) is { } anchored)
            return anchored;

        return notes?.Where(note => note.Marker == citation).Take(2).ToArray() is [var marked] ? marked : null;
    }

    private static DateOnly? ReadNoteDate(string text, string prefix)
    {
        var normalized = text.Replace('’', '\'');
        return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            DateOnly.TryParseExact(normalized[prefix.Length..].TrimEnd('.', ' ').Replace("1er ", "1 ", StringComparison.Ordinal),
                ["d MMMM yyyy", "dd MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var date)
            ? date : null;
    }

    private IConfigurationSection[] Entries(string key) =>
        Authorizations.GetChildren().Where(entry => entry["Report"] == key).Take(2).ToArray();

    private static Approval? FindApproval(IConfigurationSection[] entries)
    {
        if (entries is not [var entry] || entry["ApprovedSha256"] is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            entry["TransferAuthorization"] is not { } reference || string.IsNullOrWhiteSpace(reference))
            return null;
        var promptVersion = entry["PromptVersion"] ?? "1";
        var model = entry["Model"] ?? MobilityResponsesClient.TerraModel;
        if (promptVersion is not ("1" or "2" or "3" or "4" or "5" or "6" or "7") ||
            model is not (MobilityResponsesClient.TerraModel or MobilityResponsesClient.Model))
            return null;

        var fields = entry.GetChildren().ToDictionary(field => field.Key, StringComparer.OrdinalIgnoreCase);
        var corrections = fields.TryGetValue("Corrections", out var configuredCorrections) ? ReadCorrections(configuredCorrections) : null;
        var retirements = fields.TryGetValue("Retirements", out var configuredRetirements) ? ReadRetirements(configuredRetirements) : null;
        if (!fields.TryGetValue("Sections", out var configuredSections))
            return ReadSelection(entry) is { } single
                ? new Approval(hash.ToLowerInvariant(), reference, promptVersion, model, [single], corrections, retirements) : null;

        if (configuredSections.Value is not null || fields.ContainsKey("Anchor") || fields.ContainsKey("Paragraphs") ||
            fields.ContainsKey("Lists") || fields.ContainsKey("Notes"))
            return null;

        var sections = new SortedDictionary<string, AssembleeHearingSelection>(StringComparer.Ordinal);
        foreach (var section in configuredSections.GetChildren())
            if (ReadSelection(section) is not { } selection || !sections.TryAdd(selection.Anchor, selection))
                return null;

        return sections.Count > 0
            ? new Approval(hash.ToLowerInvariant(), reference, promptVersion, model, sections.Values.ToArray(), corrections, retirements) : null;
    }

    private static AssembleeHearingCorrection[] ReadCorrections(IConfigurationSection setting) => setting.Value is not null ? [] :
        setting.GetChildren()
            .Select(correction => new AssembleeHearingCorrection(correction["PreviousKey"] ?? "", correction["CorrectedKey"] ?? "",
                correction["Locator"] ?? ""))
            .OrderBy(correction => correction.PreviousKey, StringComparer.Ordinal)
            .ThenBy(correction => correction.CorrectedKey, StringComparer.Ordinal)
            .ThenBy(correction => correction.Locator, StringComparer.Ordinal).ToArray();

    private static AssembleeHearingRetirement[] ReadRetirements(IConfigurationSection setting) => setting.Value is not null ? [] :
        setting.GetChildren()
            .Select(retirement => new AssembleeHearingRetirement(retirement["PreviousKey"] ?? "", retirement["Locator"] ?? "",
                retirement.GetChildren().FirstOrDefault(field => field.Key.Equals("Successors", StringComparison.OrdinalIgnoreCase))
                    is { } successors ? ReadSuccessors(successors) : null))
            .OrderBy(retirement => retirement.PreviousKey, StringComparer.Ordinal)
            .ThenBy(retirement => retirement.Locator, StringComparer.Ordinal).ToArray();

    private static string[] ReadSuccessors(IConfigurationSection setting) => setting.Value is not null ? [] :
        setting.GetChildren().Select((successor, index) =>
                successor.Key == index.ToString(CultureInfo.InvariantCulture) && !successor.GetChildren().Any() ? successor.Value ?? "" : "")
            .Order(StringComparer.Ordinal).ToArray();

    private static AssembleeHearingSelection? ReadSelection(IConfigurationSection section)
    {
        var anchor = section["Anchor"];
        var paragraphs = ReadNumbers(section.GetSection("Paragraphs"));
        var lists = ReadNumbers(section.GetSection("Lists"));
        var setting = section.GetSection("Notes");
        var notes = setting.GetChildren().Select(note => note.Value ?? "").ToHashSet(StringComparer.Ordinal);
        return !string.IsNullOrWhiteSpace(anchor) && paragraphs is { Count: > 0 } && lists is not null &&
            setting.Value is null && !notes.Any(string.IsNullOrWhiteSpace)
            ? new(anchor, paragraphs, lists.Count > 0 ? lists : null, notes.Count > 0 ? notes : null) : null;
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

    private static JsonElement WithDateNote()
    {
        var schema = JsonNode.Parse(SchemaText)!;
        var item = schema["properties"]!["affiliations"]!["items"]!;
        item["properties"]!["date_note"] = new JsonObject { ["type"] = new JsonArray("string", "null") };
        item["required"]!.AsArray().Add("date_note");
        return JsonSerializer.SerializeToElement(schema);
    }

    private sealed record Approval(string Sha256, string Reference, string PromptVersion, string Model, AssembleeHearingSelection[] Sections,
        AssembleeHearingCorrection[]? Corrections, AssembleeHearingRetirement[]? Retirements)
    {
        public bool IncludesLists => Sections.Any(section => section.Lists is { Count: > 0 });
        public bool IncludesNotes => Sections.Any(section => section.Notes is { Count: > 0 });
    }
    private sealed record Prepared(ObservationDocument Document, OpenAiRequest Request, byte[] Fingerprint, string ReuseKey);
    private sealed record ReadingParagraph([property: JsonPropertyName("paragraph")] int Number,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("section"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Section,
        [property: JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind,
        [property: JsonPropertyName("notes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReadingNote[]? Notes);
    private sealed record ReadingNote([property: JsonPropertyName("anchor")] string Anchor, [property: JsonPropertyName("text")] string Text);
    private sealed record Reading([property: JsonPropertyName("affiliations")] Affiliation[] Affiliations);
    private sealed record Affiliation([property: JsonPropertyName("person")] string Person,
        [property: JsonPropertyName("role")] string Role, [property: JsonPropertyName("organization")] string Organization,
        [property: JsonPropertyName("paragraph")] int Paragraph, [property: JsonPropertyName("organization_paragraph")] int OrganizationParagraph,
        [property: JsonPropertyName("date_note")] string? DateNote);
}
