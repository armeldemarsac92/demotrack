using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class SenatAgasConnector(IHttpClientFactory clients, SenatConnector senators, TimeProvider clock)
{
    internal const string Source = "senat-agas";
    internal const string EnabledKey = "SenatAgas:Enabled";
    internal const string PdfUrl = "https://www.senat.fr/pubagas/liste_senateurs_collaborateurs.pdf";
    internal const string AlphabeticalPdfUrl = "https://www.senat.fr/pubagas/liste_collaborateurs_senateurs2.pdf";
    internal const string DirectoryUrl = "https://www.senat.fr/trombinoaga/";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal async Task<SenatAgasSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(SenatConnector.Source);
        var pdf = await DownloadAsync(client, PdfUrl, cancellationToken);
        var acquiredAt = clock.GetUtcNow();
        var paris = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(acquiredAt, "Europe/Paris");
        var acquiredOn = DateOnly.FromDateTime(paris.DateTime);
        var (edition, pages, rows) = SenatAgasPdf.Read(pdf, acquiredOn);
        var alphabeticalPdf = await DownloadAsync(client, AlphabeticalPdfUrl, cancellationToken);
        var (alphabeticalEdition, _, alphabeticalRows) = SenatAgasPdf.Read(alphabeticalPdf, acquiredOn, alphabetical: true);
        var alphabeticalCounts = alphabeticalRows.CountBy(row => (row.EmployerLabel, row.CollaboratorDisplayName)).ToDictionary();
        if (edition != alphabeticalEdition || rows.Length != alphabeticalRows.Length ||
            rows.CountBy(row => (row.EmployerLabel, row.CollaboratorDisplayName))
                .Any(pair => alphabeticalCounts.GetValueOrDefault(pair.Key) != pair.Value))
        {
            throw new InvalidDataException("Les deux listes AGAS ne couvrent pas les mêmes mentions pour la même édition.");
        }

        var directory = await DownloadAsync(client, DirectoryUrl, cancellationToken);
        var options = ReadDirectory(Utf8.GetString(directory));
        var export = await senators.ReadAsync(cancellationToken);
        var candidates = Corroborate(edition, options, export);
        return new SenatAgasSnapshot(edition, acquiredAt, pages, Hash(pdf), Hash(alphabeticalPdf), Hash(directory), export.Document.Sha256,
            rows.Select(row => row with
            {
                EmployerCandidate = candidates.GetValueOrDefault(NameKey(WithoutTitle(row.EmployerLabel)))
            }).ToArray());
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(url))
            throw new InvalidDataException("Le Sénat n’a pas renvoyé un document complet à l’URL AGAS attendue.");

        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    private static Dictionary<string, SenatAgasEmployerCandidate> Corroborate(
        DateOnly edition, IReadOnlyList<DirectoryOption> options, SenatSnapshot export)
    {
        var actorsByName = export.Actors.ToLookup(actor => NameKey($"{actor.FamilyName} {actor.GivenName}"),
            StringComparer.OrdinalIgnoreCase);
        var optionsById = options.ToLookup(option => option.SenatId, StringComparer.Ordinal);
        var mandates = export.Mandates.Where(mandate => mandate.Type == "SENAT" && mandate.StartsAt <= edition &&
            (mandate.EndsAt >= edition || (mandate.EndsAt is null && mandate.Status == "ACTIF")))
            .ToLookup(mandate => mandate.ActorId, StringComparer.Ordinal);

        var candidates = new Dictionary<string, SenatAgasEmployerCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in options.GroupBy(option => NameKey(option.Label), StringComparer.OrdinalIgnoreCase))
        {
            var option = group.First();
            if (group.Count() != 1 || optionsById[option.SenatId].Count() != 1)
                continue;

            var actors = actorsByName[group.Key];
            var actor = actors.FirstOrDefault();
            var mandateLocators = mandates[option.SenatId].Select(mandate => mandate.Locator).ToArray();
            if (actor is null || actors.Count() != 1 || actor.ExternalId != option.SenatId || mandateLocators.Length == 0)
                continue;

            candidates.Add(group.Key, new SenatAgasEmployerCandidate(actor.ExternalId,
                $"{DirectoryUrl}#select[name=senateurs]>option[value=_{option.SenatId}]", actor.Locator, mandateLocators));
        }

        return candidates;
    }

    private static DirectoryOption[] ReadDirectory(string html)
    {
        var sections = DirectorySection().Matches(html);
        if (sections.Count != 1)
            throw new InvalidDataException("Menu des sénateurs du trombinoscope AGAS introuvable ou ambigu.");

        // Legacy HTML uses omitted </option> tags. Check that the entire menu
        // consists of the empty option followed by matricule and label pairs.
        var parts = OptionStart().Split(sections[0].Groups["options"].Value);
        if (parts.Length < 3 || !string.IsNullOrWhiteSpace(parts[0]) || !EmptyOption().IsMatch(parts[1]))
            throw new InvalidDataException("Structure du menu des sénateurs du trombinoscope AGAS inattendue.");

        var options = new List<DirectoryOption>();
        foreach (var part in parts.Skip(2))
        {
            var option = DirectoryEntry().Match(part);
            var label = WebUtility.HtmlDecode(option.Groups["label"].Value).Trim();
            if (!option.Success || !DirectoryLabel().IsMatch(label))
                throw new InvalidDataException("Option de sénateur du trombinoscope AGAS invalide.");
            options.Add(new DirectoryOption(option.Groups["id"].Value, label));
        }

        return options.ToArray();
    }

    private static string WithoutTitle(string label) => label[(label.IndexOf(' ') + 1)..];

    private static string NameKey(string label) => string.Join(' ', label
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize().Replace('’', '\'');

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record DirectoryOption(string SenatId, string Label);

    [GeneratedRegex("""<select\s+name="senateurs"[^>]*>(?<options>.*?)</select\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DirectorySection();

    [GeneratedRegex(@"<option\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptionStart();

    [GeneratedRegex("""\A\s+value\s*=\s*"_"\s+selected\s*>(?:\s*</option\s*>)?\s*\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyOption();

    [GeneratedRegex("""\A\s+value\s*=\s*"_(?<id>[0-9]{5}[A-Z])"\s*>(?<label>[^<]+)(?:</option\s*>)?\s*\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectoryEntry();

    [GeneratedRegex(@"\A\p{L}[\p{L}\p{M}.'’ -]* \p{L}[\p{L}\p{M}.'’ -]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DirectoryLabel();
}

internal sealed record SenatAgasEmployerCandidate(string SenatId, string DirectoryLocator,
    string ActorLocator, IReadOnlyList<string> MandateLocators);

internal sealed record SenatAgasSnapshot(DateOnly Edition, DateTimeOffset AcquiredAt, int Pages,
    string PdfSha256, string AlphabeticalSha256, string DirectorySha256, string SenateExportSha256,
    IReadOnlyList<SenatAgasRow> Rows)
{
    internal string DocumentId
    {
        get
        {
            // Keep historical document and withdrawal keys across Senate mapping revisions.
            var hashes = Encoding.ASCII.GetBytes(PdfSha256 + AlphabeticalSha256 + DirectorySha256 + SenateExportSha256 + ":mandates-v2");
            return $"{SenatAgasConnector.Source}:v2:{Convert.ToHexStringLower(SHA256.HashData(hashes))}";
        }
    }

    internal static (string Id, string WithdrawalKey, string Name) Mention(string documentId, SenatAgasRow row)
    {
        static string Hash(params string[] values) =>
            Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

        var name = row.CollaboratorDisplayName[(row.CollaboratorDisplayName.IndexOf(' ') + 1)..];
        var normalized = name.Replace('’', '\'').Normalize().ToUpperInvariant();
        return ($"{SenatAgasConnector.Source}:collaboration:{Hash(documentId, row.Locator)}",
            $"{SenatAgasConnector.Source}:collaboration-withdrawal:{Hash(row.EmployerCandidate!.SenatId, normalized)}", name);
    }
}
