using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal sealed class AssembleeConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "assemblee";
    public const string ArchiveSource = "assemblee-archives";
    public const string ExportUrl = "https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip";
    public const string ArchiveUrl = "https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip";
    public const string VotesUrl = "https://data.assemblee-nationale.fr/static/openData/repository/17/loi/scrutins/Scrutins.json.zip";
    private const string Legislature = "17";
    private const string ActorDirectory = "json/acteur";
    private const string BodyDirectory = "json/organe";
    private const int MaxAttempts = 3;
    private const int MaxEntries = 50_000;
    private const int MaxEntryBytes = 512 * 1024;
    private const int MiB = 1024 * 1024;
    private static readonly (string Field, string Position)[] Positions =
        [("pours", "pour"), ("contres", "contre"), ("abstentions", "abstention"), ("nonVotants", "non-votant")];

    public Task<AssembleeSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        ReadMandatesAsync(historical: false, includeMinisterialOffices: false, cancellationToken);

    public Task<AssembleeSnapshot> ReadArchiveAsync(CancellationToken cancellationToken, bool includeMinisterialOffices = false) =>
        ReadMandatesAsync(historical: true, includeMinisterialOffices, cancellationToken);

    private async Task<AssembleeSnapshot> ReadMandatesAsync(bool historical, bool includeMinisterialOffices,
        CancellationToken cancellationToken)
    {
        var source = historical ? ArchiveSource : Source;
        var (payload, document, versionUpdatedAt) = historical
            ? await DownloadAsync(source, ArchiveUrl, includeMinisterialOffices ? "Mandats historiques des députés et fonctions ministérielles"
                : "Mandats historiques des députés", 32 * MiB, cancellationToken)
            : await DownloadAsync(source, ExportUrl, "Acteurs, mandats et organes de la XVIIe législature", 16 * MiB,
                cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", source);
        using var archive = OpenArchive(payload, (historical ? 192L : 64L) * MiB);
        var actors = new List<AssembleeActor>();
        var mandates = new List<AssembleeMandate>();
        var collaborations = new List<ParliamentaryCollaboration>();
        var bodies = new Dictionary<string, AssembleeBody>(StringComparer.Ordinal);
        var mandateIds = new HashSet<string>(StringComparer.Ordinal);
        var received = 0;
        var excluded = 0;
        var rejected = 0;

        foreach (var entry in archive.Entries.Where(entry => entry.FullName.StartsWith(ActorDirectory + "/", StringComparison.Ordinal)))
        {
            using var json = await ReadEntryAsync(entry, cancellationToken);
            var actor = json.RootElement.GetProperty("acteur");
            var actorId = ReadId(actor.GetProperty("uid"), "#text", "PA");
            CheckEntry(entry, ActorDirectory, actorId);
            var actorLocator = $"{entry.FullName}#$.acteur";
            var mandateField = actor.GetProperty("mandats").GetProperty("mandat");
            var actorMandates = Items(mandateField, $"{actorLocator}.mandats.mandat").ToArray();
            received += actorMandates.Length;
            if (!actorMandates.Any(item =>
                (IsMandateLegislature(Text(item.Element, "legislature"), historical) && Text(item.Element, "typeOrgane") == "ASSEMBLEE") ||
                (includeMinisterialOffices && IsMinisterialOffice(item.Element))))
            {
                excluded += actorMandates.Length;
                continue;
            }

            var civilStatus = actor.GetProperty("etatCivil");
            var identity = civilStatus.GetProperty("ident");
            var occupation = !historical &&
                actor.TryGetProperty("profession", out var profession) && profession.ValueKind == JsonValueKind.Object &&
                profession.TryGetProperty("libelleCourant", out var label) && label.ValueKind == JsonValueKind.String
                    ? Text(profession, "libelleCourant") : null;
            var mandateCount = mandates.Count;
            foreach (var (mandate, locator) in actorMandates)
            {
                var type = RequiredText(mandate, "typeOrgane");
                var ministerialOffice = includeMinisterialOffices && IsMinisterialOffice(mandate);
                if (!ministerialOffice && (!IsMandateLegislature(Text(mandate, "legislature"), historical) ||
                    (historical ? type != "ASSEMBLEE" : !IsParliamentaryMandate(type))))
                {
                    excluded++;
                    continue;
                }

                var mandateId = ReadId(mandate, "uid", "PM");
                if (!mandateIds.Add(mandateId) || ReadId(mandate, "acteurRef", "PA") != actorId)
                {
                    throw new InvalidDataException("L’export de l’Assemblée contient un mandat dupliqué ou un acteur incohérent.");
                }

                JsonElement collaborators = default;
                if (!historical && type == "ASSEMBLEE" && !mandate.TryGetProperty("collaborateurs", out collaborators))
                {
                    throw new InvalidDataException("La rubrique des collaborateurs manque dans un mandat de député.");
                }

                var startsAt = ReadDate(mandate, "dateDebut");
                var endsAt = ReadDate(mandate, "dateFin");
                if (endsAt < startsAt || (historical && (startsAt is null || (!ministerialOffice && endsAt is null))))
                {
                    rejected++;
                    continue;
                }

                var bodyId = ReadId(mandate.GetProperty("organes"), "organeRef", "PO");
                if (!bodies.TryGetValue(bodyId, out var body))
                {
                    var bodyEntry = archive.GetEntry($"{BodyDirectory}/{bodyId}.json")
                        ?? throw new InvalidDataException("L’organe référencé dans un mandat est absent de l’export de l’Assemblée.");
                    using var bodyJson = await ReadEntryAsync(bodyEntry, cancellationToken);
                    var organ = bodyJson.RootElement.GetProperty("organe");
                    CheckEntry(bodyEntry, BodyDirectory, ReadId(organ, "uid", "PO"));
                    body = new AssembleeBody(bodyId, RequiredText(organ, "libelle"), RequiredText(organ, "codeType"),
                        $"{bodyEntry.FullName}#$.organe");
                    bodies.Add(bodyId, body);
                }

                if (type != body.Type)
                {
                    throw new InvalidDataException("Le type de l’organe référencé diffère du type porté par le mandat.");
                }

                var quality = mandate.GetProperty("infosQualite");
                var title = Text(quality, "libQualiteSex") ?? RequiredText(quality, "libQualite");
                mandates.Add(new AssembleeMandate(mandateId, actorId, bodyId, type, title,
                    startsAt, endsAt, ReadDate(mandate, "datePublication"), locator));
                if (collaborators.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    ReadCollaborations(collaborators, actorId, mandateId, bodyId, locator, collaborations);
                }
            }

            if (!historical || mandates.Count > mandateCount)
            {
                actors.Add(new AssembleeActor(actorId, RequiredText(identity, "prenom"), RequiredText(identity, "nom"),
                    $"{actorLocator}.etatCivil.ident", occupation,
                    occupation is null ? null : $"{actorLocator}.profession.libelleCourant",
                    !historical && actor.TryGetProperty("uri_hatvp", out var uri) && uri.ValueKind == JsonValueKind.String
                        ? Text(actor, "uri_hatvp") : null,
                    ReadBirthDate(civilStatus, actorLocator)));
            }
        }

        if (actors.Count == 0 || !mandates.Any(mandate => mandate.Type == "ASSEMBLEE"))
        {
            throw new InvalidDataException("L’export de l’Assemblée ne contient aucun mandat de député exploitable.");
        }

        return new AssembleeSnapshot(document, actors, bodies.Values.ToArray(), mandates, collaborations, received, excluded, rejected,
            versionUpdatedAt);
    }

    private static void ReadCollaborations(JsonElement collaborators, string actorId, string mandateId, string bodyId,
        string locator, List<ParliamentaryCollaboration> collaborations)
    {
        foreach (var (group, groupLocator) in Items(collaborators, $"{locator}.collaborateurs"))
        {
            if (group.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("collaborateur", out var rows))
            {
                throw new InvalidDataException("La rubrique des collaborateurs a un format inattendu.");
            }

            if (rows.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            foreach (var (row, rowLocator) in Items(rows, $"{groupLocator}.collaborateur"))
            {
                var startsAt = ReadDate(row, "dateDebut");
                var endsAt = ReadDate(row, "dateFin");
                if (endsAt < startsAt)
                {
                    throw new InvalidDataException("Les dates d’une collaboration parlementaire sont incohérentes.");
                }

                collaborations.Add(new ParliamentaryCollaboration(actorId, mandateId, bodyId,
                    RequiredText(row, "prenom"), RequiredText(row, "nom"), startsAt, endsAt, rowLocator));
            }
        }
    }

    public async IAsyncEnumerable<AssembleeScrutin> ReadVotesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (payload, document, versionUpdatedAt) = await DownloadAsync(Source, VotesUrl, "Scrutins publics et votes nominatifs", 96 * MiB,
            cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        using var archive = OpenArchive(payload, 768L * MiB);
        foreach (var entry in archive.Entries)
        {
            using var json = await ReadEntryAsync(entry, cancellationToken);
            var scrutin = json.RootElement.GetProperty("scrutin");
            var number = RequiredText(scrutin, "numero");
            var scrutinId = RequiredText(scrutin, "uid");
            if (number.Any(character => !char.IsAsciiDigit(character)) || scrutinId != $"VTANR5L{Legislature}V{number}" ||
                RequiredText(scrutin, "legislature") != Legislature)
            {
                throw new InvalidDataException("L’identifiant du scrutin de l’Assemblée est incohérent.");
            }

            CheckEntry(entry, "json", scrutinId);
            var locator = $"{entry.FullName}#$.scrutin";
            var votes = RequiredText(scrutin, "modePublicationDesVotes") == "DecompteNominatif"
                ? ReadIndividualVotes(scrutin, locator)
                : [];
            yield return new AssembleeScrutin(document, scrutinId, number, RequiredText(scrutin, "titre"),
                ReadDate(scrutin, "dateScrutin"), RequiredText(scrutin.GetProperty("sort"), "code"), locator, votes,
                versionUpdatedAt);
        }
    }

    private static List<AssembleeVote> ReadIndividualVotes(JsonElement scrutin, string locator)
    {
        var votes = new List<AssembleeVote>();
        var actors = new HashSet<string>(StringComparer.Ordinal);
        var groups = scrutin.GetProperty("ventilationVotes").GetProperty("organe").GetProperty("groupes").GetProperty("groupe");
        foreach (var (group, groupLocator) in Items(groups, $"{locator}.ventilationVotes.organe.groupes.groupe"))
        {
            var count = group.GetProperty("vote").GetProperty("decompteNominatif");
            if (count.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            foreach (var (field, position) in Positions)
            {
                var category = count.GetProperty(field);
                if (category.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                foreach (var (voter, voteLocator) in Items(category.GetProperty("votant"),
                    $"{groupLocator}.vote.decompteNominatif.{field}.votant"))
                {
                    var actorId = ReadId(voter, "acteurRef", "PA");
                    if (!actors.Add(actorId))
                    {
                        throw new InvalidDataException("Un acteur apparaît plusieurs fois dans le décompte nominatif d’un scrutin.");
                    }

                    var delegated = RequiredText(voter, "parDelegation") switch
                    {
                        "true" => true,
                        "false" => false,
                        _ => throw new InvalidDataException("La délégation du vote est invalide.")
                    };
                    votes.Add(new AssembleeVote(actorId, ReadId(voter, "mandatRef", "PM"), position, delegated, voteLocator,
                        Text(voter, "causePositionVote")));
                }
            }
        }

        return votes;
    }

    private async Task<(byte[] Payload, SourceDocument Document, string? VersionUpdatedAt)> DownloadAsync(
        string source, string url, string dataset, int byteLimit, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(source);
        for (var attempt = 1; ; attempt++)
        {
            var delay = TimeSpan.FromSeconds(attempt * 2);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                using var activity = Telemetry.Activities.StartActivity("ingestion.download");
                activity?.SetTag("source", source);
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    await response.Content.LoadIntoBufferAsync(byteLimit, timeout.Token);
                    var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
                    var filename = url[(url.LastIndexOf('/') + 1)..];
                    Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", source));
                    var document = new SourceDocument($"{source}:{hash}", "Assemblée nationale", dataset, filename,
                        url, dataset, clock.GetUtcNow().ToString("O"), null, filename, "Licence ouverte Etalab", hash);
                    return (payload, document, response.Content.Headers.LastModified?.ToString("O"));
                }

                var retryAfter = response.Headers.RetryAfter;
                delay = retryAfter?.Delta ?? (retryAfter?.Date - clock.GetUtcNow()) ?? delay;
                if (attempt == MaxAttempts || delay > TimeSpan.FromSeconds(30) || !IsTransient(response.StatusCode))
                {
                    response.EnsureSuccessStatusCode();
                    throw new InvalidDataException("L’Assemblée nationale n’a pas renvoyé un export complet.");
                }
            }
            catch (HttpRequestException exception) when (attempt < MaxAttempts && exception.StatusCode is null &&
                exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                    HttpRequestError.ResponseEnded)
            {
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxAttempts)
                {
                    throw new TimeoutException("Le téléchargement de l’export de l’Assemblée nationale a expiré.");
                }
            }

            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, clock, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode code) => code is HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static bool IsMandateLegislature(string? legislature, bool historical) =>
        historical ? legislature is "11" or "12" or "13" or "14" or "15" or "16" : legislature == Legislature;

    private static bool IsMinisterialOffice(JsonElement mandate) =>
        Text(mandate, "typeOrgane") == "MINISTERE" && Text(mandate, "@xsi:type") == "MandatSimple_Type";

    private static bool IsParliamentaryMandate(string type) => type is "ASSEMBLEE" or "BUREAU" or "COMPER" or
        "COMNL" or "CMP" or "CNPE" or "CNPS" or "CONFPT" or "DELEG" or "DELEGBUREAU" or "GP" or
        "MISINFO" or "MISINFOCOM" or "MISINFOPRE" or "OFFPAR" or "ORGEXTPARL";

    private static ZipArchive OpenArchive(byte[] payload, long totalByteLimit)
    {
        var archive = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read);
        try
        {
            if (archive.Entries.Count is 0 or > MaxEntries || archive.Entries.Sum(entry => entry.Length) > totalByteLimit ||
                archive.Entries.Any(entry => entry.Length is <= 0 or > MaxEntryBytes) ||
                archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count)
            {
                throw new InvalidDataException("L’archive de l’Assemblée est vide, dupliquée ou hors limites.");
            }

            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static async Task<JsonDocument> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        await using var stream = entry.Open();
        var content = new byte[checked((int)entry.Length)];
        await stream.ReadExactlyAsync(content, cancellationToken);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException("La taille du JSON diffère de la taille annoncée dans l’archive de l’Assemblée.");
        }

        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("L’archive de l’Assemblée contient un JSON invalide.");
        }
    }

    private static void CheckEntry(ZipArchiveEntry entry, string directory, string id)
    {
        if (entry.FullName != $"{directory}/{id}.json")
        {
            throw new InvalidDataException("Un identifiant de l’Assemblée ne correspond pas à son fichier dans l’archive.");
        }
    }

    private static IEnumerable<(JsonElement Element, string Locator)> Items(JsonElement source, string locator)
    {
        if (source.ValueKind == JsonValueKind.Object)
        {
            yield return (source, locator);
            yield break;
        }

        var index = 0;
        foreach (var item in source.EnumerateArray())
        {
            yield return (item, $"{locator}[{index++}]");
        }
    }

    private static string ReadId(JsonElement source, string field, string prefix)
    {
        var id = RequiredText(source, field);
        if (id.Length <= prefix.Length || !id.StartsWith(prefix, StringComparison.Ordinal) ||
            id[prefix.Length..].Any(character => !char.IsAsciiDigit(character)))
        {
            throw new InvalidDataException($"Le champ {field} de l’Assemblée contient un identifiant invalide.");
        }

        return id;
    }

    private static string RequiredText(JsonElement source, string field) => Text(source, field)
        ?? throw new InvalidDataException($"Le champ {field} est absent dans l’export de l’Assemblée.");

    private static string? Text(JsonElement source, string field)
    {
        if (!source.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static DateOnly? ReadDate(JsonElement source, string field)
    {
        var text = Text(source, field);
        if (text is null)
        {
            return null;
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new InvalidDataException($"Le champ {field} de l’Assemblée contient une date invalide.");
    }

    private static PersonBirthDate? ReadBirthDate(JsonElement civilStatus, string actorLocator)
    {
        if (!civilStatus.TryGetProperty("infoNaissance", out var birth) || birth.ValueKind != JsonValueKind.Object ||
            !birth.TryGetProperty("dateNais", out var date) || date.ValueKind != JsonValueKind.String)
            return null;

        return PersonBirthDate.ParseIso(date.GetString(), $"{actorLocator}.etatCivil.infoNaissance.dateNais");
    }
}

internal sealed record AssembleeSnapshot(SourceDocument Document, IReadOnlyList<AssembleeActor> Actors,
    IReadOnlyList<AssembleeBody> Bodies, IReadOnlyList<AssembleeMandate> Mandates,
    IReadOnlyList<ParliamentaryCollaboration> Collaborations, int Received, int Excluded, int Rejected, string? VersionUpdatedAt);
internal sealed record AssembleeActor(string ExternalId, string GivenName, string FamilyName, string Locator,
    string? DeclaredProfession, string? ProfessionLocator, string? HatvpDossier = null,
    [property: JsonIgnore] PersonBirthDate? BirthDate = null);
internal sealed record AssembleeBody(string ExternalId, string Name, string Type, string Locator);
internal sealed record AssembleeMandate(string ExternalId, string ActorId, string BodyId, string Type, string Title,
    DateOnly? StartsAt, DateOnly? EndsAt, DateOnly? PublishedAt, string Locator);
internal sealed record AssembleeScrutin(SourceDocument Document, string ExternalId, string Number, string Title,
    DateOnly? Date, string Result, string Locator, IReadOnlyList<AssembleeVote> Votes, string? VersionUpdatedAt);
internal sealed record AssembleeVote(
    string ActorId, string MandateId, string Position, bool ByDelegation, string Locator, string? PositionReasonCode);
