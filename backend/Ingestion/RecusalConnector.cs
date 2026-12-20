using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record RecusalArchiveReference(string ActNumber, string SignedAt, string ReferenceUrl);

internal sealed record RegisteredRecusal(string Id, string ActNumber, string Role, string SignedAt,
    SourceDocument Document, string Locator, string ReferenceUrl);

internal sealed record RecusalRegister(RegisteredRecusal[] Decrees, int Rejected, int Duplicates,
    DateTimeOffset ProviderUpdatedAt, SourceDocument Document);

internal sealed record HistoricalRecusal(string Id, string ActNumber, string Role, string? Scope, string? TransferTo,
    string SignedAt, SourceDocument Document, string Locator, string ReferenceUrl, string RegisteredReferenceUrl,
    string? EffectiveAt, string Passage, string TextId, string? Nor);

internal sealed record HistoricalRecusalCollection(string ArchiveName, DateTime EditionOrder, string CollectedAt,
    DateTimeOffset ProviderUpdatedAt, string RegisterSha256, IReadOnlyList<HistoricalRecusal> Measures,
    int RegisteredEligible, int Ambiguous, int Missing, int Unsupported, int RegisterRejected, int RegisterDuplicates);

internal sealed partial class RecusalConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "recusals";
    private const string DatasetUrl = "https://www.data.gouv.fr/api/1/datasets/5a3a630088ee38031ddf0a1e/";
    private const string DatasetPath = "/resources/registre-de-prevention-des-conflits-d-interets/";
    private const int MaxRegisterBytes = 2 * 1024 * 1024;
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly string[] DecreeTags = ["Decret_conflit_2", "Decret_conflit_2_1", "Decret_conflit_2_2"];

    // Public observation keys issued before the switch to numbered keys (f00c53d).
    // They preserve withdrawals. Never use them to select or identify a source article.
    private static readonly Dictionary<string, string> IssuedKeys = ReadIssuedKeys();

    private static Dictionary<string, string> ReadIssuedKeys()
    {
        using var keys = typeof(RecusalConnector).Assembly.GetManifestResourceStream("Recusals.ObservationKeys")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(keys)!;
    }

    internal static string NumberedKey(string number) => $"{Source}:decret:{number}";
    internal static string ObservationKey(string number) => IssuedKeys.GetValueOrDefault(NumberedKey(number), NumberedKey(number));

    public async Task<RecusalRegister> ReadAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var client = clients.CreateClient(Source);
        using var download = Telemetry.Activities.StartActivity("ingestion.download");
        download?.SetTag("source", Source);
        var metadata = await DownloadAsync(client, new Uri(DatasetUrl), "application/json", timeout.Token);
        using var catalogue = JsonDocument.Parse(metadata);
        var resource = catalogue.RootElement.GetProperty("resources").EnumerateArray()
            .Where(item => item.GetProperty("format").GetString() == "xml" && item.GetProperty("type").GetString() == "main")
            .Select(item => new
            {
                Url = item.GetProperty("url").GetString(),
                PublishedAt = item.GetProperty("last_modified").GetDateTimeOffset()
            })
            .OrderByDescending(item => item.PublishedAt)
            .FirstOrDefault();
        if (resource is null || !Uri.TryCreate(resource.Url, UriKind.Absolute, out var url) ||
            url is not
            {
                Scheme: "https", IsDefaultPort: true, Host: "static.data.gouv.fr", UserInfo.Length: 0,
                Query.Length: 0, Fragment.Length: 0
            } || !url.AbsolutePath.StartsWith(DatasetPath, StringComparison.Ordinal) ||
            !url.AbsolutePath.EndsWith(".xml", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Le registre du Premier ministre ne référence pas un export XML officiel.");
        }

        var xml = await DownloadAsync(client, url, "application/xml", timeout.Token);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        var document = new SourceDocument($"{Source}:registre:{hash}", "Premier ministre",
            "Registre de prévention des conflits d’intérêts", "5a3a630088ee38031ddf0a1e", url.AbsoluteUri,
            "Registre de prévention des conflits d’intérêts – export XML", clock.GetUtcNow().ToString("O"),
            resource.PublishedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Path.GetFileName(url.AbsolutePath),
            "Licence ouverte Etalab", hash);
        return ReadRegister(xml, document, resource.PublishedAt, timeout.Token);
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, Uri url, string mediaType, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != mediaType)
        {
            throw new InvalidDataException("Le registre de prévention des conflits d’intérêts a renvoyé un format inattendu.");
        }

        await response.Content.LoadIntoBufferAsync(MaxRegisterBytes, token);
        var payload = await response.Content.ReadAsByteArrayAsync(token);
        Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
        return payload;
    }

    private static RecusalRegister ReadRegister(byte[] payload, SourceDocument document, DateTimeOffset providerUpdatedAt,
        CancellationToken token)
    {
        using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
        parse?.SetTag("source", Source);
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxRegisterBytes
        });
        var root = XElement.Load(reader);
        if (root.Name != "Gouvernements")
        {
            throw new InvalidDataException("La racine XML du registre de prévention a changé.");
        }

        var records = new List<RegisteredRecusal>();
        var rejected = 0;
        var ministers = root.Elements("Gouvernement").Elements("Ministere").Elements("Ministre");
        foreach (var minister in ministers)
        {
            token.ThrowIfCancellationRequested();
            var role = Normalize((string?)minister.Element("Fonction") ?? "");
            foreach (var decree in minister.Elements().Where(decree => DecreeTags.Contains(decree.Name.LocalName)))
            {
                var title = Normalize((string?)decree.Element("Titre_decret") ?? "");
                var link = ((string?)decree.Element("Url_decret"))?.Trim();
                if (title.Length == 0 && string.IsNullOrEmpty(link))
                {
                    continue;
                }

                var header = DecreeTitle().Match(title);
                if (ReadSignatureDate(header) is not { } date || role.Length == 0 ||
                    !Uri.TryCreate(link, UriKind.Absolute, out var reference) ||
                    reference is not
                    {
                        Scheme: "https", IsDefaultPort: true, Host: "www.legifrance.gouv.fr", UserInfo.Length: 0,
                        Fragment.Length: 0, Query: "" or "?isSuggest=true"
                    } || !DecreePath().IsMatch(reference.AbsolutePath))
                {
                    rejected++;
                    continue;
                }

                var number = header.Groups["number"].Value;
                var path = DecreePath().Match(reference.AbsolutePath);
                if (path.Groups["reference"].Success && (!MatchesEliSignature(path, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) ||
                    path.Groups["reference"].Value.Contains('-') && path.Groups["reference"].Value != number))
                {
                    rejected++;
                    continue;
                }
                records.Add(new RegisteredRecusal(ObservationKey(number), number, role,
                    date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    document, $"Export XML du registre, décret n° {number}", reference.OriginalString));
            }
        }

        var decrees = records.GroupBy(record => record.Id, StringComparer.Ordinal).Select(group =>
        {
            var decree = group.First();
            if (group.Any(record => record.SignedAt != decree.SignedAt || record.ReferenceUrl != decree.ReferenceUrl))
            {
                throw new InvalidDataException($"Le registre contient des références divergentes pour le décret {decree.ActNumber}.");
            }

            return decree with { Role = string.Join(" · ", group.Select(record => record.Role).Distinct(StringComparer.Ordinal)) };
        }).ToArray();
        return new RecusalRegister(decrees, rejected, records.Count - decrees.Length, providerUpdatedAt, document);
    }

    [GeneratedRegex(@"\ADécret n[°º] (?<number>[0-9]{4}-[0-9]+) du (?<date>[0-9]{1,2}(?:er)? [\p{L}]+ [0-9]{4})(?:\s|\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DecreeTitle();

    [GeneratedRegex(@"\A/(?:eli/decret/(?<year>[0-9]{4})/(?<month>[0-9]{1,2})/(?<day>[0-9]{1,2})/(?<reference>[A-Z0-9-]+)/jo/texte/?|(?:jorf|loda)/id/(?<cid>JORFTEXT[0-9]{12})/?)\z",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DecreePath();

    public async Task<HistoricalRecusalCollection> ReadHistoricalAsync(CancellationToken cancellationToken,
        IReadOnlyList<RecusalArchiveReference>? previousArticles = null)
    {
        var register = await ReadAsync(cancellationToken);
        if (register.Rejected > (register.Decrees.Length + register.Duplicates + register.Rejected) * 0.2)
            throw new InvalidDataException("La couverture du registre des déports est anormalement réduite.");
        if (previousArticles is { Count: > 0 })
        {
            // A historical article is its own source. Its receipt remains a valid
            // lookup key even when the current government export omits the notice.
            var known = register.Decrees.Select(item => item.ActNumber).ToHashSet(StringComparer.Ordinal);
            var previous = previousArticles.Where(item => !known.Contains(item.ActNumber)).Select(item => new RegisteredRecusal(
                ObservationKey(item.ActNumber), item.ActNumber, "", item.SignedAt, register.Document, "", item.ReferenceUrl));
            register = register with { Decrees = [.. register.Decrees, .. previous] };
        }
        using var client = clients.CreateClient(Source);
        return await JorfConnector.ReadStockRecusalsAsync(client, register,
            clock.GetUtcNow().ToString("O"), cancellationToken);
    }

    internal static bool MatchesArchiveReference(RegisteredRecusal decree, string cid, string? nor)
    {
        var link = DecreePath().Match(new Uri(decree.ReferenceUrl).AbsolutePath);
        if (link.Groups["cid"].Success)
        {
            return cid == link.Groups["cid"].Value;
        }

        if (!link.Success)
        {
            return false;
        }

        var reference = link.Groups["reference"].Value;
        return MatchesEliSignature(link, decree.SignedAt) &&
            (reference.Contains('-') ? reference == decree.ActNumber : reference == nor);
    }

    private static bool MatchesEliSignature(Match link, string signature)
    {
        var year = link.Groups["year"].Value;
        var month = link.Groups["month"].Value.PadLeft(2, '0');
        var day = link.Groups["day"].Value.PadLeft(2, '0');
        return $"{year}-{month}-{day}" == signature;
    }

    internal static bool MatchesArchiveTitle(string title, RegisteredRecusal decree)
    {
        var heading = DecreeTitle().Match(Normalize(title));
        return ReadSignatureDate(heading)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == decree.SignedAt &&
            heading.Groups["number"].Value == decree.ActNumber;
    }

    internal static string ReferenceKey(string referenceUrl)
    {
        var link = DecreePath().Match(new Uri(referenceUrl).AbsolutePath);
        if (link.Groups["cid"].Success)
            return "cid:" + link.Groups["cid"].Value;
        var reference = link.Groups["reference"].Value;
        return reference.Contains('-') ? "number:" + reference : "nor:" + reference;
    }

    private static DateOnly? ReadSignatureDate(Match heading) =>
        heading.Success && DateOnly.TryParseExact(heading.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal),
            "d MMMM yyyy", French, DateTimeStyles.None, out var date) ? date : null;

    private static string Normalize(string value) =>
        string.Join(' ', value.Replace('’', '\'').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Normalize(NormalizationForm.FormC);
}
