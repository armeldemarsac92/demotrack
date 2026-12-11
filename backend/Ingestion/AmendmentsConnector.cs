using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal sealed record ParliamentaryAmendment(
    SourceDocument Document, string ExternalId, string TextId, string Number, DateOnly? Date,
    string? Status, string Url, string Locator, IReadOnlyList<AmendmentSignatory> Signatories,
    IReadOnlyList<string>? ProviderIds = null);

internal sealed record AmendmentSignatory(string ActorId, string Role, string Locator, int? ProviderRank = null);

internal sealed partial class AmendmentsConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string AssembleeSource = "assemblee-amendments";
    public const string SenatSource = "senat-amendments";
    public const string AssembleeUrl = "https://data.assemblee-nationale.fr/static/openData/repository/17/loi/amendements_div_legis/Amendements.json.zip";
    public const string SenatUrl = "https://data.senat.fr/data/ameli/ameli.zip";
    private const int CoverageDays = 90;
    private const int MiB = 1024 * 1024;

    public IAsyncEnumerable<ParliamentaryAmendment> ReadAssembleeAsync(CancellationToken token) =>
        ReadAssembleeAsync(null, token);

    public IAsyncEnumerable<ParliamentaryAmendment> ReadAssembleeAsync(DateOnly start, DateOnly end,
        CancellationToken token) => ReadAssembleeAsync(DateWindow(start, end), token);

    private async IAsyncEnumerable<ParliamentaryAmendment> ReadAssembleeAsync(
        (DateOnly Start, DateOnly End)? window,
        [EnumeratorCancellation] CancellationToken token)
    {
        await using var spool = CreateSpool();
        var document = await DownloadAsync(spool, AssembleeSource, AssembleeUrl, "Assemblée nationale",
            "Amendements de la 17e législature", "Amendements.json.zip",
            "Licence ouverte (https://data.assemblee-nationale.fr/licence-ouverte-open-licence)", 768L * MiB, token);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", AssembleeSource);
        using var archive = new ZipArchive(spool, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > 350_000 || archive.Entries.Any(entry => entry.Length is <= 0 or > MiB) ||
            archive.Entries.Sum(entry => entry.Length) > 3L * 1024 * MiB)
        {
            throw new InvalidDataException("L’archive des amendements de l’Assemblée est vide ou hors limites.");
        }

        var (start, end) = window ?? RecentDates();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var received = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            await using var stream = entry.Open();
            var bytes = new byte[(int)entry.Length];
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException("La taille d’un amendement de l’Assemblée diffère de la taille annoncée.");
            }
            using var json = JsonDocument.Parse(bytes);
            var amendment = json.RootElement.GetProperty("amendement");
            var cycle = amendment.GetProperty("cycleDeVie");
            var date = Date(JsonText(cycle, "dateDepot"));
            if (date is null || date < start || date > end)
            {
                continue;
            }

            var id = JsonText(amendment, "uid");
            var textId = JsonText(amendment, "texteLegislatifRef");
            var path = entry.FullName.Split('/');
            // The archive uses this directory for records without the usual grouping. The UID still addresses the official JSON.
            var ungrouped = path.Length == 4 && path[1] == "incorrect_data";
            if (id is null || !id.StartsWith("AMANR5L17", StringComparison.Ordinal) || !id.All(char.IsAsciiLetterOrDigit) ||
                textId is null || !textId.All(char.IsAsciiLetterOrDigit) || path.Length != 4 || path[0] != "json" ||
                (!ungrouped && (path[1].Length == 0 || !path[1].All(char.IsAsciiLetterOrDigit))) ||
                path[2] != textId || path[3] != $"{id}.json" || !ids.Add(id))
            {
                throw new InvalidDataException("Identifiant ou emplacement d’un amendement de l’Assemblée incohérent.");
            }

            var identification = amendment.GetProperty("identification");
            var number = JsonText(identification, "numeroLong") ?? throw new InvalidDataException("Numéro d’amendement absent.");
            var locator = $"{entry.FullName}#$.amendement";
            var url = ungrouped
                ? $"https://www.assemblee-nationale.fr/dyn/opendata/{id}.json"
                : AssembleePage(textId, number, JsonText(identification, "prefixeOrganeExamen")) ?? document.Url;
            var signatories = ReadAssembleeSignatories(amendment.GetProperty("signataires"), locator);
            received++;
            yield return new ParliamentaryAmendment(document, id, textId, number, date, JsonText(cycle, "sort"), url,
                locator, signatories);
        }
        activity?.SetTag("records.scanned", archive.Entries.Count);
        activity?.SetTag("records.in_scope", received);
        RecordScope(AssembleeSource, received);
    }

    private static IReadOnlyList<AmendmentSignatory> ReadAssembleeSignatories(JsonElement source, string locator)
    {
        var author = source.GetProperty("auteur");
        if (JsonText(author, "typeAuteur") is not ("Député" or "Rapporteur"))
        {
            return [];
        }

        var named = new Dictionary<string, AmendmentSignatory>(StringComparer.Ordinal);
        var authorId = JsonText(author, "acteurRef");
        if (IsAssembleeActor(authorId))
        {
            named.Add(authorId!, new AmendmentSignatory(authorId!, "auteur", $"{locator}.signataires.auteur.acteurRef"));
        }
        var cosignatories = source.GetProperty("cosignataires");
        if (cosignatories.ValueKind == JsonValueKind.Object && cosignatories.TryGetProperty("acteurRef", out var actors))
        {
            var path = $"{locator}.signataires.cosignataires.acteurRef";
            if (actors.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var actor in actors.EnumerateArray())
                {
                    AddCosignatory(actor, $"{path}[{index++}]");
                }
            }
            else
            {
                AddCosignatory(actors, path);
            }
        }
        return named.Values.ToArray();

        void AddCosignatory(JsonElement value, string reference)
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } id && IsAssembleeActor(id))
            {
                named.TryAdd(id, new AmendmentSignatory(id, "cosignataire", reference));
            }
        }
    }

    private static string? AssembleePage(string textId, string number, string? scope)
    {
        var textMarker = textId.IndexOf("L17B", StringComparison.Ordinal);
        if (textMarker < 0 || scope is null || !SafeSegment(scope) || !SafeSegment(number))
        {
            return null;
        }
        var textNumber = textId[(textMarker + 4)..];
        if (textNumber.StartsWith("TC", StringComparison.Ordinal))
        {
            textNumber = textNumber[2..];
        }
        if (!int.TryParse(textNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }
        return FormattableString.Invariant($"https://www.assemblee-nationale.fr/dyn/17/amendements/{value:D4}/{scope}/{number}");
    }

    private async Task<SourceDocument> DownloadAsync(FileStream spool, string source, string url, string producer,
        string dataset, string filename, string license, long limit, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        activity?.SetTag("source", source);
        using var client = clients.CreateClient(source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var contentLength = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(url) ||
            contentLength <= 0 || contentLength > limit)
        {
            throw new InvalidDataException("L’archive des amendements est incomplète ou hors limites.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (spool.Length + read > limit)
            {
                throw new InvalidDataException("L’archive des amendements dépasse la limite de téléchargement.");
            }
            await spool.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            hash.AppendData(buffer.AsSpan(0, read));
        }
        if (spool.Length == 0 || (contentLength is { } expected && spool.Length != expected))
        {
            throw new InvalidDataException("L’archive des amendements est tronquée.");
        }
        Telemetry.DownloadBytes.Add(spool.Length, new KeyValuePair<string, object?>("source", source));
        var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        spool.Position = 0;
        return new SourceDocument($"{source}:{sha256}", producer, dataset, filename, url, dataset,
            clock.GetUtcNow().ToString("O"), response.Content.Headers.LastModified?.ToString("O"), filename, license, sha256);
    }

    private static FileStream CreateSpool() => new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    private (DateOnly Start, DateOnly End) RecentDates()
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        return (today.AddDays(1 - CoverageDays), today);
    }

    private static (DateOnly Start, DateOnly End) DateWindow(DateOnly start, DateOnly end) => start <= end
        ? (start, end)
        : throw new ArgumentOutOfRangeException(nameof(end), "La fin doit suivre le début de la période d’amendements.");

    private static DateOnly? Date(string? value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : null;

    private static string? JsonText(JsonElement obj, string field) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : null;

    private static bool IsAssembleeActor(string? id) => id is { Length: > 2 } &&
        id.StartsWith("PA", StringComparison.Ordinal) && id[2..].All(char.IsAsciiDigit);

    private static bool SafeSegment(string value) => value.Length > 0 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static void RecordScope(string source, int received) =>
        Telemetry.Records.Add(received, new KeyValuePair<string, object?>("source", source), new("outcome", "in_scope"));
}
