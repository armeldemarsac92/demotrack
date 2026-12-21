using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal sealed class SenatConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "senat";
    public const string ExportUrl = "https://data.senat.fr/data/senateurs/export_sens.zip";
    public const string VotesUrl = "https://data.senat.fr/data/dosleg/dosleg.zip";
    public const string License = "Licence ouverte du Sénat (https://data.senat.fr/licence/)";
    internal const string SenatorsFile = "export_sens.sql";
    private const string VotesFile = "dosleg.sql";
    private const int MiB = 1024 * 1024;
    private const int MaxLineBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    public async Task<SenatSnapshot> ReadAsync(CancellationToken cancellationToken, bool includeCanonicalDetails = false)
    {
        var (payload, document) = await DownloadAsync(ExportUrl, "Sénateurs, mandats et commissions", SenatorsFile,
            cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);

        var actors = new Dictionary<string, SenatActor>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, SenatBody>(StringComparer.Ordinal);
        var mandates = new Dictionary<string, SenatMandate>(StringComparer.Ordinal);
        var ministerialOffices = new Dictionary<string, SenatMinisterialOffice>(StringComparer.Ordinal);
        var rejectedTerms = new List<SenatMandate>();
        var committeeRoles = new List<(string MembershipId, SenatMandate Role)>();
        var bureauTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        var committeeTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        var received = 0;
        var excluded = 0;
        var rejected = 0;
        string[] tables = ["sen", "elusen", "bur", "senbur", "com", "memcom", "foncom", "fonmemcom"];
        if (includeCanonicalDetails)
            tables = [.. tables, "minind"];
        await foreach (var row in ReadRowsAsync(payload, SenatorsFile, tables, cancellationToken))
        {
            switch (row.Table)
            {
                case "sen":
                    var actorId = ActorId(row, "senmat");
                    const string professionField = "sendespro";
                    var profession = includeCanonicalDetails ? row.Value(professionField) : null;
                    actors.Add(actorId, new SenatActor(actorId, row.Required("senprenomuse"), row.Required("sennomuse"),
                        row.Locator(SenatorsFile, actorId), profession,
                        profession is null ? null : row.Locator(SenatorsFile, $"{actorId}:{professionField}"),
                        row.BirthDate(actorId)));
                    break;
                case "elusen":
                    received++;
                    var term = Mandate(row, "eluid", ActorId(row, "senmat"), "senat", "SENAT", "Mandat de sénateur",
                        "eludatdeb", "eludatfin", row.Date("eludatelu"));
                    if (!AddMandate(mandates, term, ref rejected))
                        rejectedTerms.Add(term);
                    break;
                case "minind":
                    var officeId = row.Number("minid").ToString(CultureInfo.InvariantCulture);
                    var office = new SenatMinisterialOffice($"minind:{officeId}", ActorId(row, "senmat"), row.Required("evelil"),
                        row.OfficeDate("mindatdeb", "minanndeb"), row.OfficeDate("mindatfin", "minannfin"),
                        row.Required("temvalcod"), row.Locator(SenatorsFile, officeId));
                    ministerialOffices.Add(office.ExternalId, office);
                    break;
                case "bur":
                    if (row.Required("burcod") != "AUCUNSEN")
                    {
                        bureauTitles.Add(row.Required("burcod"), row.Required("burlib"));
                    }
                    break;
                case "senbur":
                    received++;
                    var bureauRole = row.Required("burcod");
                    if (bureauRole == "AUCUNSEN")
                    {
                        excluded++;
                        break;
                    }
                    AddMandate(mandates, Mandate(row, "senburid", ActorId(row, "senmat"), "bureau", "BUREAU",
                        Lookup(bureauTitles, bureauRole, row), "senburdatdeb", "senburdatfin"), ref rejected);
                    break;
                case "com":
                    var code = row.Required("orgcod");
                    var bodyId = $"commission:{code}";
                    var name = row.Value("evelib") ?? row.Value("evelil") ?? row.Required("evelic");
                    bodies.Add(bodyId, new SenatBody(bodyId, name, row.Required("typorgcod"), row.Locator(SenatorsFile, code)));
                    break;
                case "memcom":
                    received++;
                    var membershipTitle = row.Value("memcomtitsup") switch
                    {
                        "TITULAIRE" => "Membre titulaire",
                        "SUPPLEANT" => "Membre suppléant",
                        _ => "Membre"
                    };
                    var commissionId = $"commission:{row.Required("orgcod")}";
                    AddMandate(mandates, Mandate(row, "memcomid", ActorId(row, "senmat"), commissionId, "COMMISSION",
                        membershipTitle, "memcomdatdeb", "memcomdatfin"), ref rejected);
                    break;
                case "foncom":
                    if (row.Required("foncomcod") != "MEMBRECOM")
                    {
                        committeeTitles.Add(row.Required("foncomcod"), row.Required("foncomlib"));
                    }
                    break;
                case "fonmemcom":
                    received++;
                    var committeeRole = row.Required("foncomcod");
                    if (committeeRole == "MEMBRECOM")
                    {
                        excluded++;
                        break;
                    }
                    committeeRoles.Add(($"memcom:{row.Number("memcomid")}", Mandate(row, "fonmemcomid", "", "", "COMMISSION",
                        Lookup(committeeTitles, committeeRole, row), "fonmemcomdatdeb", "fonmemcomdatfin")));
                    break;
            }
        }

        foreach (var (membershipId, role) in committeeRoles)
        {
            if (!mandates.TryGetValue(membershipId, out var membership))
            {
                rejected++;
                continue;
            }
            AddMandate(mandates, role with { ActorId = membership.ActorId, BodyId = membership.BodyId }, ref rejected);
        }

        // The institution and its bureau are identified by their source relations rather than a commission code.
        bodies.Add("senat", new SenatBody("senat", "Sénat", "SENAT", $"{SenatorsFile}#elusen"));
        bodies.Add("bureau", new SenatBody("bureau", "Bureau du Sénat", "BUREAU", $"{SenatorsFile}#bur"));
        var resolved = mandates.Values.Where(mandate =>
            actors.ContainsKey(mandate.ActorId) && bodies.ContainsKey(mandate.BodyId)).ToArray();
        rejected += mandates.Count - resolved.Length;
        if (actors.Count == 0 || !resolved.Any(mandate => mandate.Type == "SENAT"))
        {
            throw new InvalidDataException("L’export du Sénat ne contient aucun mandat sénatorial exploitable.");
        }

        var resolvedOffices = ministerialOffices.Values.Where(office => actors.ContainsKey(office.ActorId)).ToArray();
        return new SenatSnapshot(document, actors.Values.ToArray(), bodies.Values.ToArray(), resolved,
            rejectedTerms.Where(term => actors.ContainsKey(term.ActorId)).ToArray(), received, excluded, rejected)
        {
            MinisterialOffices = resolvedOffices,
            UnresolvedMinisterialOffices = ministerialOffices.Count - resolvedOffices.Length
        };
    }

    public async IAsyncEnumerable<SenatScrutin> ReadVotesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (payload, document) = await DownloadAsync(VotesUrl, "DOSLEG, scrutins publics et positions nominatives", VotesFile,
            cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);

        var scrutins = new Dictionary<(int Session, int Number), SenatScrutin>();
        var positions = new Dictionary<int, string>();
        var statuses = new Dictionary<int, string>();
        var actorIds = new HashSet<string>(StringComparer.Ordinal);
        var votes = new Dictionary<(int Session, int Number), Dictionary<string, VoteRow>>();
        var withoutBallot = 0;
        var received = 0;
        await foreach (var row in ReadRowsAsync(payload, VotesFile, ["scr", "posvot", "stavot", "votsen"], cancellationToken))
        {
            switch (row.Table)
            {
                case "scr":
                    var key = ScrutinKey(row);
                    var id = FormattableString.Invariant($"{key.Session}-{key.Number}");
                    var majority = row.Number("scrmaj");
                    var votesFor = row.Number("scrpou");
                    // A zero in scrmaj leaves the ordinary majority of votes cast to be calculated.
                    var adopted = majority > 0 ? votesFor >= majority : votesFor > row.Number("scrcon");
                    var date = row.Date("scrdateff") ?? row.Date("scrdat")
                        ?? throw new InvalidDataException($"Date de scrutin absente à {row.Location}.");
                    scrutins.Add(key, new SenatScrutin(document, id, key.Number.ToString(CultureInfo.InvariantCulture),
                        row.Required("scrint"), date, adopted ? "adopté" : "rejeté", row.Locator(VotesFile, id), []));
                    break;
                case "posvot":
                    positions.Add(row.Number("posvotcod"), row.Required("posvotlib"));
                    break;
                case "stavot":
                    statuses.Add(row.Number("stavotidt"), row.Required("stavotlib"));
                    break;
                case "votsen":
                    received++;
                    var scrutin = ScrutinKey(row);
                    if (!scrutins.ContainsKey(scrutin))
                    {
                        withoutBallot++;
                        break;
                    }
                    if (!votes.TryGetValue(scrutin, out var voters))
                    {
                        votes.Add(scrutin, voters = new Dictionary<string, VoteRow>(StringComparer.Ordinal));
                    }
                    var actorId = KeepActorId(ActorId(row, "senmat"));
                    var delegatorId = row.Value("senmatdel") is null ? null : KeepActorId(ActorId(row, "senmatdel"));
                    voters.Add(actorId, new VoteRow(Lookup(positions, row.Number("posvotcod"), row), delegatorId,
                        Lookup(statuses, row.Number("stavotidt"), row), row.LineNumber));
                    break;
            }
        }

        if (scrutins.Count == 0 || votes.Count == 0)
        {
            throw new InvalidDataException("DOSLEG ne contient aucun scrutin avec des positions nominatives exploitables.");
        }
        activity?.SetTag("senat.votes.received", received);
        activity?.SetTag("senat.votes.without_ballot", withoutBallot);
        Telemetry.Records.Add(withoutBallot, new("source", SenatVotes.Source), new("outcome", "missing_ballot"));
        foreach (var (key, scrutin) in scrutins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var individualVotes = votes.Remove(key, out var voters)
                ? voters.Select(voter => new SenatVote(voter.Key, voter.Value.Position, voter.Value.DelegatorId, voter.Value.Status,
                    CopyRow.FormatLocator(VotesFile, "votsen", voter.Value.LineNumber, $"{scrutin.ExternalId}:{voter.Key}"))).ToArray()
                : [];
            yield return scrutin with { Votes = individualVotes, PositionsWithoutBallot = withoutBallot };
        }

        string KeepActorId(string id)
        {
            if (actorIds.TryGetValue(id, out var existing))
            {
                return existing;
            }
            actorIds.Add(id);
            return id;
        }
    }

    private async Task<(byte[] Payload, SourceDocument Document)> DownloadAsync(string url, string dataset, string entry,
        CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        activity?.SetTag("source", Source);
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(url))
        {
            throw new InvalidDataException("Le Sénat n’a pas renvoyé un export complet à l’URL attendue.");
        }
        await response.Content.LoadIntoBufferAsync(32 * MiB, timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var updatedAt = response.Content.Headers.LastModified
            ?? throw new InvalidDataException("La date de dernière mise à jour de l’export du Sénat est absente.");
        var filename = url[(url.LastIndexOf('/') + 1)..];
        Telemetry.DownloadBytes.Add(payload.Length, SourceTag);
        return (payload, new SourceDocument($"{Source}:{hash}", "Sénat", dataset, filename, url, dataset,
            clock.GetUtcNow().ToString("O"), updatedAt.ToString("O"), entry, License, hash));
    }

    private static async IAsyncEnumerable<CopyRow> ReadRowsAsync(byte[] payload, string filename, string[] tables,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read);
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != filename ||
            archive.Entries[0].Length is <= 0 or > 192L * MiB)
        {
            throw new InvalidDataException("L’archive du Sénat est vide, inattendue ou hors limites.");
        }

        var entry = archive.Entries[0];
        var expected = new HashSet<string>(tables, StringComparer.Ordinal);
        var missing = new HashSet<string>(expected, StringComparer.Ordinal);
        await using var stream = entry.Open();
        var chunk = new byte[64 * 1024];
        using var partialLine = new MemoryStream();
        var lineNumber = 0;
        long bytesRead = 0;
        string? table = null;
        Dictionary<string, int>? columns = null;
        var hasRows = false;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            bytesRead += read;
            if (bytesRead > entry.Length)
            {
                throw new InvalidDataException("La taille décompressée de l’export du Sénat dépasse la taille annoncée.");
            }

            var start = 0;
            while (start < read)
            {
                var newline = Array.IndexOf(chunk, (byte)'\n', start, read - start);
                var length = (newline >= 0 ? newline : read) - start;
                if (partialLine.Length + length > MaxLineBytes)
                {
                    throw new InvalidDataException("Une ligne de l’export du Sénat dépasse la taille autorisée.");
                }
                if (newline < 0)
                {
                    partialLine.Write(chunk, start, length);
                    break;
                }

                var line = partialLine.Length == 0
                    ? Utf8.GetString(chunk, start, length)
                    : CompleteLine(partialLine, chunk, start, length);
                line = line.TrimEnd('\r');
                lineNumber++;
                start = newline + 1;
                if (table is null)
                {
                    if (!line.StartsWith("COPY ", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var opening = line.IndexOf(" (", StringComparison.Ordinal);
                    const string ending = ") FROM stdin;";
                    if (opening <= 5 || !line.EndsWith(ending, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"En-tête COPY invalide à {filename} ligne {lineNumber}.");
                    }
                    table = line[5..opening];
                    if (!expected.Contains(table))
                    {
                        continue;
                    }
                    if (!missing.Remove(table))
                    {
                        throw new InvalidDataException($"Bloc COPY en double pour la table {table}.");
                    }
                    var columnNames = line[(opening + 2)..^ending.Length].Split(", ");
                    columns = columnNames.Select((name, index) => (name, index))
                        .ToDictionary(column => column.name, column => column.index, StringComparer.Ordinal);
                    hasRows = false;
                }
                else if (line == @"\.")
                {
                    if (columns is not null && !hasRows)
                    {
                        throw new InvalidDataException($"Bloc COPY vide pour la table {table}.");
                    }
                    table = null;
                    columns = null;
                }
                else if (columns is not null)
                {
                    var fields = line.Split('\t');
                    if (fields.Length != columns.Count)
                    {
                        throw new InvalidDataException($"Ligne COPY invalide dans {table}, ligne {lineNumber}.");
                    }
                    hasRows = true;
                    yield return new CopyRow(table, lineNumber, columns, fields);
                }
            }
        }

        if (bytesRead != entry.Length || table is not null || missing.Count != 0 || partialLine.Length != 0)
        {
            throw new InvalidDataException("L’export du Sénat est incomplet ou des blocs COPY attendus sont absents.");
        }
    }

    private static string CompleteLine(MemoryStream partialLine, byte[] chunk, int start, int length)
    {
        partialLine.Write(chunk, start, length);
        var line = Utf8.GetString(partialLine.GetBuffer(), 0, (int)partialLine.Length);
        partialLine.SetLength(0);
        return line;
    }

    private static bool AddMandate(Dictionary<string, SenatMandate> mandates, SenatMandate mandate, ref int rejected)
    {
        if (mandate.EndsAt < mandate.StartsAt)
        {
            rejected++;
            return false;
        }
        mandates.Add(mandate.ExternalId, mandate);
        return true;
    }

    private static SenatMandate Mandate(CopyRow row, string idField, string actorId, string bodyId, string type, string title,
        string startField, string endField, DateOnly? electedAt = null)
    {
        var id = row.Number(idField).ToString(CultureInfo.InvariantCulture);
        return new SenatMandate($"{row.Table}:{id}", actorId, bodyId, type, title, row.Date(startField), row.Date(endField),
            electedAt, row.Required("temvalcod"), row.Locator(SenatorsFile, id));
    }

    private static (int Session, int Number) ScrutinKey(CopyRow row) => (row.Number("sesann"), row.Number("scrnum"));

    private static string Lookup<TKey>(Dictionary<TKey, string> values, TKey key, CopyRow row) where TKey : notnull =>
        values.TryGetValue(key, out var value) ? value : throw new InvalidDataException($"Référence absente à {row.Location}.");

    private static string ActorId(CopyRow row, string field)
    {
        var id = row.Required(field);
        if (id.Length != 6 || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new InvalidDataException($"Matricule de sénateur invalide à {row.Location}.");
        }
        return id;
    }

    private readonly record struct VoteRow(string Position, string? DelegatorId, string Status, int LineNumber);

    private readonly record struct CopyRow(string Table, int LineNumber, Dictionary<string, int> Columns, string[] Fields)
    {
        public string Location => $"{Table} ligne {LineNumber}";
        public string Locator(string filename, string key) => FormatLocator(filename, Table, LineNumber, key);
        public static string FormatLocator(string filename, string table, int line, string key) =>
            FormattableString.Invariant($"{filename}#L{line} ({table}:{key})");

        public string Required(string field) => Value(field)
            ?? throw new InvalidDataException($"Champ {field} vide à {Location}.");

        public int Number(string field) => int.TryParse(Required(field), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : throw new InvalidDataException($"Champ {field} entier invalide à {Location}.");

        public DateOnly? Date(string field)
        {
            var value = Value(field);
            if (value is null)
            {
                return null;
            }
            if (value.Length is 10 or 19 &&
                DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return date;
            }
            throw new InvalidDataException($"Champ {field} de date invalide à {Location}.");
        }

        public SenatOfficeDate? OfficeDate(string dayField, string yearField)
        {
            if (Date(dayField) is { } day)
                return new SenatOfficeDate(day, "day", Required(dayField));

            var rawYear = Value(yearField);
            if (rawYear is null)
                return null;
            if (rawYear.Length == 4 && int.TryParse(rawYear, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                && year is >= 1 and <= 9999)
                return new SenatOfficeDate(new DateOnly(year, 1, 1), "year", rawYear);

            throw new InvalidDataException($"Champ {yearField} d’année invalide à {Location}.");
        }

        public PersonBirthDate? BirthDate(string actorId)
        {
            const string field = "sendatnai";
            if (!Columns.TryGetValue(field, out var index))
                return null;

            var value = Fields[index].Trim();
            if (DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                value = timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            return PersonBirthDate.ParseIso(value, Locator(SenatorsFile, $"{actorId}:{field}"));
        }

        public string? Value(string field)
        {
            if (!Columns.TryGetValue(field, out var index))
            {
                throw new InvalidDataException($"Colonne {field} absente de la table {Table}.");
            }
            var value = Fields[index];
            if (value == @"\N")
            {
                return null;
            }
            value = value.Contains('\\') ? Unescape(value).Trim() : value.Trim();
            return value.Length > 0 ? value : null;
        }

        private string Unescape(string value)
        {
            var result = new StringBuilder(value.Length);
            for (var index = 0; index < value.Length; index++)
            {
                var current = value[index];
                if (current == '\\')
                {
                    if (++index == value.Length)
                    {
                        throw new InvalidDataException($"Échappement COPY incomplet à {Location}.");
                    }
                    current = value[index] switch
                    {
                        '\\' => '\\',
                        'b' => '\b',
                        'f' => '\f',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        'v' => '\v',
                        _ => throw new InvalidDataException($"Échappement COPY inattendu à {Location}.")
                    };
                }
                result.Append(current);
            }
            return result.ToString();
        }
    }
}

internal sealed record SenatSnapshot(SourceDocument Document, IReadOnlyList<SenatActor> Actors,
    IReadOnlyList<SenatBody> Bodies, IReadOnlyList<SenatMandate> Mandates, IReadOnlyList<SenatMandate> RejectedTerms,
    int Received, int Excluded, int Rejected)
{
    // Ministerial functions have their own source relation and no parliamentary body.
    public IReadOnlyList<SenatMinisterialOffice> MinisterialOffices { get; init; } = [];
    public int UnresolvedMinisterialOffices { get; init; }
}
internal sealed record SenatActor(string ExternalId, string GivenName, string FamilyName, string Locator,
    string? DeclaredProfession, string? ProfessionLocator, [property: JsonIgnore] PersonBirthDate? BirthDate = null);
internal sealed record SenatBody(string ExternalId, string Name, string Type, string Locator);
internal sealed record SenatMandate(string ExternalId, string ActorId, string BodyId, string Type, string Title,
    DateOnly? StartsAt, DateOnly? EndsAt, DateOnly? ElectedAt, string Status, string Locator);
internal sealed record SenatOfficeDate(DateOnly Value, string Precision, string Raw)
{
    public DateOnly Latest => Precision == "year" ? new DateOnly(Value.Year, 12, 31) : Value;
}
internal sealed record SenatMinisterialOffice(string ExternalId, string ActorId, string Title,
    SenatOfficeDate? StartsAt, SenatOfficeDate? EndsAt, string Status, string Locator)
{
    public bool TemporalConflict => EndsAt?.Latest < StartsAt?.Value;
}
internal sealed record SenatScrutin(SourceDocument Document, string ExternalId, string Number, string Title,
    DateOnly Date, string Result, string Locator, IReadOnlyList<SenatVote> Votes, int PositionsWithoutBallot = 0);
internal sealed record SenatVote(string ActorId, string Position, string? DelegatorId, string Status, string Locator);
