using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;

namespace Demotrack.Ingestion;

internal sealed partial class AmendmentsConnector
{
    private const string AmeliEntry = "var/opt/opendata/ameli.sql";

    public IAsyncEnumerable<ParliamentaryAmendment> ReadSenatAsync(CancellationToken token) => ReadSenatAsync(null, token);

    public IAsyncEnumerable<ParliamentaryAmendment> ReadSenatAsync(DateOnly start, DateOnly end,
        CancellationToken token) => ReadSenatAsync(DateWindow(start, end), token);

    private async IAsyncEnumerable<ParliamentaryAmendment> ReadSenatAsync(
        (DateOnly Start, DateOnly End)? window,
        [EnumeratorCancellation] CancellationToken token)
    {
        await using var spool = CreateSpool();
        var archiveDocument = await DownloadAsync(spool, SenatSource, SenatUrl, "Sénat", "AMELI, amendements du Sénat",
            "ameli.zip", "Licence ouverte du Sénat (https://data.senat.fr/licence/)", 512L * MiB, token);
        var document = archiveDocument with { Filename = AmeliEntry };
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", SenatSource);
        using var archive = new ZipArchive(spool, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != AmeliEntry ||
            archive.Entries[0].Length is <= 0 or > 2L * 1024 * MiB)
        {
            throw new InvalidDataException("L’archive AMELI est vide, inattendue ou hors limites.");
        }

        var (start, end) = window ?? RecentDates();
        var entry = archive.Entries[0];
        // A rectification can belong to a different year. Follow the history of the keys that touch this scope.
        var scopeHistory = window is null ? null : await SenatScopeHistoryAsync(entry, start, end, token);
        var amendments = new Dictionary<(string Text, string Number), SenatAmendmentRow>();
        var texts = new Dictionary<string, (string Session, string Number, bool InCommittee)>(StringComparer.Ordinal);
        var sessions = new Dictionary<string, int>(StringComparer.Ordinal);
        var statuses = new Dictionary<string, string?>(StringComparer.Ordinal);
        var senators = new Dictionary<string, string>(StringComparer.Ordinal);
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var named = new Dictionary<string, List<(string SenatorId, int Rank, string Locator)>>(StringComparer.Ordinal);
        var latestIds = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;

        await foreach (var row in ReadAmeliRowsAsync(entry, token))
        {
            switch (row.Table)
            {
                case "amd":
                    scanned++;
                    if (scopeHistory is not null)
                    {
                        // The first pass validates the keys of dated filings in scope. Other rows can have incomplete keys.
                        var textId = row.Value("txtid");
                        var number = row.Value("num");
                        if (textId is null || number is null || !scopeHistory.TryGetValue((textId, number), out var providerIds))
                        {
                            break;
                        }
                        // Even a revision without public filing facts supplies a raw withdrawal key.
                        providerIds.Add(row.Required("id"));
                    }
                    var date = SenatFilingDate(row);
                    if (date is null || (scopeHistory is null && (date < start || date > end)) ||
                        row.Value("typ") is not ("A" or "S"))
                    {
                        break;
                    }
                    var key = (row.Required("txtid"), row.Required("num"));
                    var id = row.Required("id");
                    var revision = row.Number("rev");
                    var locator = row.Locator(id);
                    var filing = new SenatFiling(date.Value, revision, locator);
                    // AMELI changes amd.id on rectification; only the last revision is public.
                    if (amendments.TryGetValue(key, out var previous))
                    {
                        if (scopeHistory is not null && (previous.Filing.Date < filing.Date ||
                            (previous.Filing.Date == filing.Date && previous.Filing.Revision < filing.Revision)))
                        {
                            filing = previous.Filing;
                        }
                        if (revision < previous.Revision)
                        {
                            if (scopeHistory is not null && filing != previous.Filing)
                            {
                                amendments[key] = previous with { Filing = filing };
                            }
                            break;
                        }
                        if (revision == previous.Revision)
                        {
                            throw new InvalidDataException("AMELI contient deux révisions de même rang pour un amendement.");
                        }
                        latestIds.Remove(previous.Id);
                    }
                    amendments[key] = new SenatAmendmentRow(id, date.Value, revision, row.Required("nomentid"),
                        row.Value("sorid"), locator, filing);
                    if (!latestIds.Add(id) && scopeHistory is not null)
                    {
                        throw new InvalidDataException("AMELI contient plusieurs amendements portant le même identifiant.");
                    }
                    break;
                case "amdsen":
                    var amendmentId = row.Required("amdid");
                    if (!latestIds.Contains(amendmentId))
                    {
                        break;
                    }
                    if (!named.TryGetValue(amendmentId, out var signatories))
                    {
                        named.Add(amendmentId, signatories = []);
                    }
                    var senatorId = row.Required("senid");
                    signatories.Add((senatorId, row.Number("rng"), row.Locator($"{amendmentId}:{senatorId}")));
                    break;
                case "sen_ameli":
                    if (row.Value("mat") is { Length: 6 } actorId && actorId.All(char.IsAsciiLetterOrDigit))
                    {
                        senators.Add(row.Required("entid"), actorId);
                    }
                    break;
                case "grppol_ameli":
                    groups.Add(row.Required("entid"));
                    break;
                case "txt_ameli":
                    if (row.Value("sesdepid") is { } sessionId && row.Value("numabs") is { } textNumber)
                    {
                        texts.Add(row.Required("id"), (sessionId, textNumber, row.Value("txttyp") == "C"));
                    }
                    break;
                case "ses":
                    sessions.Add(row.Required("id"), row.Number("ann"));
                    break;
                case "sor":
                    statuses.Add(row.Required("id"), row.Value("lib"));
                    break;
            }
        }

        activity?.SetTag("records.scanned", scanned);
        var received = 0;
        foreach (var ((textId, number), row) in amendments)
        {
            token.ThrowIfCancellationRequested();
            if (row.Filing.Date < start || row.Filing.Date > end)
            {
                continue;
            }
            var url = document.Url;
            if (texts.TryGetValue(textId, out var text) && sessions.TryGetValue(text.Session, out var year) &&
                SafeSegment(number) && SafeSegment(text.Number))
            {
                var committeePath = text.InCommittee ? "/commissions" : "";
                url = FormattableString.Invariant(
                    $"https://www.senat.fr/amendements{committeePath}/{year:D4}-{year + 1:D4}/{text.Number}/Amdt_{number}.html");
            }
            // amdsen records named signatories. grppol_ameli only identifies collective depositors.
            var signatories = new Dictionary<string, AmendmentSignatory>(StringComparer.Ordinal);
            if ((scopeHistory is not null || !groups.Contains(row.DepositorEntity)) && named.TryGetValue(row.Id, out var names))
            {
                foreach (var (senatorId, rank, locator) in names.OrderBy(name => name.Rank))
                {
                    if (senators.TryGetValue(senatorId, out var actorId))
                    {
                        signatories.TryAdd(actorId, new AmendmentSignatory(actorId,
                            rank == 0 ? "auteur" : "cosignataire", $"{locator}; sen_ameli:entid={senatorId},mat={actorId}", rank));
                    }
                }
            }
            var status = row.StatusId is null ? null : statuses.GetValueOrDefault(row.StatusId);
            var proofLocator = row.Date == row.Filing.Date ? row.Locator : $"{row.Locator}; {row.Filing.Locator}";
            received++;
            yield return new ParliamentaryAmendment(document, row.Id, textId, number, row.Filing.Date, status, url,
                proofLocator, signatories.Values.ToArray(), scopeHistory?[(textId, number)]);
        }
        activity?.SetTag("records.in_scope", received);
        RecordScope(SenatSource, received);
    }

    private static async Task<Dictionary<(string Text, string Number), List<string>>> SenatScopeHistoryAsync(ZipArchiveEntry entry,
        DateOnly start, DateOnly end, CancellationToken token)
    {
        var history = new Dictionary<(string Text, string Number), List<string>>();
        await foreach (var row in ReadAmeliRowsAsync(entry, token, amendmentsOnly: true))
        {
            if (SenatFilingDate(row) is { } date && date >= start && date <= end && row.Value("typ") is ("A" or "S"))
            {
                history.TryAdd((row.Required("txtid"), row.Required("num")), []);
            }
        }
        return history;
    }

    private static DateOnly? SenatFilingDate(AmeliRow row)
    {
        var timestamp = row.Value("datdep");
        return timestamp is { Length: >= 10 } ? Date(timestamp[..10]) : null;
    }

    private static async IAsyncEnumerable<AmeliRow> ReadAmeliRowsAsync(ZipArchiveEntry entry,
        [EnumeratorCancellation] CancellationToken token, bool amendmentsOnly = false)
    {
        var required = new HashSet<string>(["amd", "amdsen", "sen_ameli", "grppol_ameli", "txt_ameli", "ses", "sor"],
            StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await using var stream = entry.Open();
        var buffer = new byte[128 * 1024];
        using var partial = new MemoryStream();
        string? table = null;
        Dictionary<string, int>? columns = null;
        var lineNumber = 0;
        long totalBytes = 0;
        var latin1 = false;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            totalBytes += read;
            if (totalBytes > entry.Length)
            {
                throw new InvalidDataException("L’export AMELI dépasse la taille décompressée annoncée.");
            }

            var start = 0;
            while (start < read)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                var length = (newline >= 0 ? newline : read) - start;
                if (partial.Length + length > 2 * MiB)
                {
                    throw new InvalidDataException("Une ligne de l’export AMELI dépasse la taille autorisée.");
                }
                if (newline < 0 || partial.Length > 0)
                {
                    partial.Write(buffer, start, length);
                }
                if (newline < 0)
                {
                    break;
                }
                var line = partial.Length == 0
                    ? Encoding.Latin1.GetString(buffer, start, length)
                    : Encoding.Latin1.GetString(partial.GetBuffer(), 0, (int)partial.Length);
                partial.SetLength(0);
                start = newline + 1;
                lineNumber++;
                if (table is null)
                {
                    latin1 |= line == "SET client_encoding = 'LATIN1';";
                    if (!line.StartsWith("COPY ", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    const string ending = ") FROM stdin;";
                    var opening = line.IndexOf(" (", StringComparison.Ordinal);
                    if (!latin1 || opening <= 5 || !line.EndsWith(ending, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"En-tête COPY d’AMELI inattendu à la ligne {lineNumber}.");
                    }
                    table = line[5..opening];
                    if (required.Contains(table))
                    {
                        if (!seen.Add(table) || (table == "amdsen" && !seen.Contains("amd")))
                        {
                            throw new InvalidDataException($"Ordre ou répétition inattendu du bloc COPY {table} dans AMELI.");
                        }
                        if (!amendmentsOnly || table == "amd")
                        {
                            columns = line[(opening + 2)..^ending.Length].Split(", ").Select((name, index) => (name, index))
                                .ToDictionary(column => column.name, column => column.index, StringComparer.Ordinal);
                        }
                    }
                }
                else if (line == @"\.")
                {
                    if (amendmentsOnly && table == "amd")
                    {
                        yield break;
                    }
                    table = null;
                    columns = null;
                }
                else if (columns is not null)
                {
                    var fields = line.Split('\t');
                    if (fields.Length != columns.Count)
                    {
                        throw new InvalidDataException($"Ligne COPY invalide dans AMELI, table {table}, ligne {lineNumber}.");
                    }
                    yield return new AmeliRow(table, lineNumber, columns, fields);
                }
            }
        }
        if (totalBytes != entry.Length || table is not null || partial.Length != 0 || !seen.SetEquals(required))
        {
            throw new InvalidDataException("L’export AMELI est tronqué ou des blocs attendus sont absents.");
        }
    }

    private readonly record struct SenatAmendmentRow(string Id, DateOnly Date, int Revision, string DepositorEntity,
        string? StatusId, string Locator, SenatFiling Filing);

    private readonly record struct SenatFiling(DateOnly Date, int Revision, string Locator);

    private readonly record struct AmeliRow(string Table, int Line, Dictionary<string, int> Columns, string[] Fields)
    {
        public string Locator(string id) => FormattableString.Invariant($"{AmeliEntry}#L{Line} ({Table}:{id})");

        public string? Value(string column)
        {
            if (!Columns.TryGetValue(column, out var index))
            {
                throw new InvalidDataException($"Colonne {column} absente de la table {Table} d’AMELI.");
            }
            var value = Fields[index];
            return value == @"\N" || string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        public string Required(string column) => Value(column)
            ?? throw new InvalidDataException($"Champ AMELI {Table}.{column} absent à la ligne {Line}.");

        public int Number(string column) => int.TryParse(Required(column), NumberStyles.None, CultureInfo.InvariantCulture,
            out var value) ? value : throw new InvalidDataException($"Entier AMELI {Table}.{column} invalide à la ligne {Line}.");
    }
}
