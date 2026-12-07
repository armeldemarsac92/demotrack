using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record RegisteredRecusal(string Id, string ActNumber, string Role, string SignedAt,
    SourceDocument Document, string Locator, string ReferenceUrl);

internal sealed record RecusalRegister(RegisteredRecusal[] Decrees, int Rejected, int Duplicates,
    DateTimeOffset ProviderUpdatedAt);

internal sealed record HistoricalRecusal(string Id, string ActNumber, string Role, string Scope, string TransferTo,
    string SignedAt, SourceDocument Document, string Locator, string ReferenceUrl, string? EffectiveAt, string Passage);

internal sealed partial class RecusalConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "recusals";
    private const string DatasetUrl = "https://www.data.gouv.fr/api/1/datasets/5a3a630088ee38031ddf0a1e/";
    private const string DatasetPath = "/resources/registre-de-prevention-des-conflits-d-interets/";
    private const int MaxRegisterBytes = 2 * 1024 * 1024;
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly string[] DecreeTags = ["Decret_conflit_2", "Decret_conflit_2_1", "Decret_conflit_2_2"];
    private static readonly RecusalSelection[] Selections =
    [
        new("JORFTEXT000052473212", "JORFARTI000052473216", "2025-1039",
            "Le ministre de l'Europe et des affaires étrangères",
            "ne connaît pas des actes de toute nature relatifs spécifiquement au groupe Uber ou à la société eXplain.",
            LegacyArticleId: true),
        new("JORFTEXT000052473424", "JORFARTI000052473428", "2025-1042",
            "Le ministre de l'enseignement supérieur, de la recherche et de l'espace",
            "ne connaît pas des actes de toute nature relatifs à la société CNES Participations.",
            LegacyArticleId: true),
        new("JORFTEXT000053626013", "JORFARTI000053626017", "2026-165",
            "Le ministre des transports",
            "ne connaît pas de toute décision concernant directement l'association « Avenir Transports ».",
            TransferQualifier: " du ministre des transports à l'égard de cette association", LegacyArticleId: true),
        new("JORFTEXT000051672401", "JORFARTI000051672405", "2025-475",
            "Le ministre auprès de la ministre d'État, ministre de l'éducation nationale, de l'enseignement supérieur et de la recherche, chargé de l'enseignement supérieur et de la recherche",
            "ne connaît pas des actes de toute nature relatifs à la société CNES Participations.",
            TransferTo: "ministre d'État, ministre de l'éducation nationale, de l'enseignement supérieur et de la recherche",
            RecipientArticle: "la", LegalBasis: "2-2"),
        new("JORFTEXT000051745498", "JORFARTI000051745501", "2025-543",
            "La ministre auprès de la ministre du travail, de la santé, des solidarités et des familles, chargée du travail et de l'emploi",
            "ne connaît pas des actes de toute nature relatifs à la société Unibail-Rodamco-Westfield.",
            TransferTo: "ministre du travail, de la santé, des solidarités et des familles",
            RecipientArticle: "la", LegalBasis: "2-2", ScopeSeparator: ", "),
        new("JORFTEXT000052820347", "JORFARTI000052820350", "2025-1104",
            "La ministre déléguée auprès de la ministre de la transition écologique, de la biodiversité et des négociations internationales sur le climat et la nature, chargée de la mer et de la pêche",
            "ne connaît pas des actes de toute nature relatifs : - au Yacht Club de France ; - à l'Institut français de la mer ; - à l'Académie de marine.",
            TransferTo: "ministre de la transition écologique, de la biodiversité et des négociations internationales sur le climat et la nature",
            RecipientArticle: "la", LegalBasis: "2-2", ScopeSeparator: ", ",
            TransferQualifier: " de la ministre déléguée à l'égard de ces entités")
    ];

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
            url is not { Scheme: "https", IsDefaultPort: true, Host: "static.data.gouv.fr", UserInfo.Length: 0,
                Query.Length: 0, Fragment.Length: 0 } || !url.AbsolutePath.StartsWith(DatasetPath, StringComparison.Ordinal) ||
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
                if (!header.Success || !DateOnly.TryParseExact(header.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal),
                        "d MMMM yyyy", French, DateTimeStyles.None, out var date) || role.Length == 0 ||
                    !Uri.TryCreate(link, UriKind.Absolute, out var reference) ||
                    reference is not { Scheme: "https", IsDefaultPort: true, Host: "www.legifrance.gouv.fr", UserInfo.Length: 0,
                        Fragment.Length: 0, Query: "" or "?isSuggest=true" } || !DecreePath().IsMatch(reference.AbsolutePath))
                {
                    rejected++;
                    continue;
                }

                var number = header.Groups["number"].Value;
                var historical = Selections.SingleOrDefault(selection => selection.ActNumber == number);
                var id = historical?.Id ?? RegisterId(number);
                records.Add(new RegisteredRecusal(id, number, role, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    document, $"Export XML du registre, décret n° {number}", reference.AbsoluteUri));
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
        return new RecusalRegister(decrees, rejected, records.Count - decrees.Length, providerUpdatedAt);
    }

    [GeneratedRegex(@"\ADécret n[°º] (?<number>[0-9]{4}-[0-9]+) du (?<date>[0-9]{1,2}(?:er)? [\p{L}]+ [0-9]{4})(?:\s|\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DecreeTitle();

    [GeneratedRegex(@"\A/(?:eli/decret/[0-9]{4}/[0-9]{1,2}/[0-9]{1,2}/[A-Z0-9-]+/jo/texte/?|(?:jorf|loda)/id/JORFTEXT[0-9]{12}/?)\z",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DecreePath();

    public async Task<IReadOnlyList<HistoricalRecusal>> ReadHistoricalAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        var articleIds = Selections.Select(selection => selection.ArticleId).ToHashSet(StringComparer.Ordinal);
        var (archiveName, articles) = await JorfConnector.ReadStockArticlesAsync(client, articleIds, cancellationToken);
        using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
        parse?.SetTag("source", Source);
        return Selections.Select(selection => ReadMeasure(selection, archiveName, articles[selection.ArticleId])).ToArray();
    }

    private HistoricalRecusal ReadMeasure(RecusalSelection selection, string archiveName, byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024
        });
        var article = XElement.Load(reader);
        var metadata = article.Element("META");
        var common = metadata?.Element("META_COMMUN");
        var context = article.Element("CONTEXTE")?.Element("TEXTE");
        var title = context?.Elements("TITRE_TXT").FirstOrDefault(element => (string?)element.Attribute("id_txt") == selection.ActId)?.Value;
        var content = article.Element("BLOC_TEXTUEL")?.Element("CONTENU");
        var passage = CollapseWhitespace(string.Join(' ', content?.DescendantNodes().OfType<XText>().Select(node => node.Value) ?? []));
        var expectedText = $"{selection.Role}{selection.ScopeSeparator}{selection.Scope} " +
            $"Conformément à l'article {selection.LegalBasis} du décret du 22 janvier 1959 susvisé, les attributions correspondantes" +
            $"{selection.TransferQualifier} sont exercées par {selection.RecipientArticle} {selection.TransferTo}.";
        if (article.Name != "ARTICLE" || (string?)common?.Element("ORIGINE") != "JORF" ||
            (string?)common?.Element("ID") != selection.ArticleId ||
            (string?)metadata?.Element("META_SPEC")?.Element("META_ARTICLE")?.Element("NUM") != "1" ||
            (string?)context?.Attribute("cid") != selection.ActId || (string?)context?.Attribute("nature") != "DECRET" ||
            (string?)context?.Attribute("num") != selection.ActNumber ||
            title is null || !title.StartsWith($"Décret n° {selection.ActNumber} du ", StringComparison.Ordinal) ||
            Normalize(passage) != Normalize(expectedText))
        {
            throw new InvalidDataException($"L’article {selection.ArticleId} ne confirme pas la sélection du registre ({selection.ActNumber}).");
        }

        var signedAt = ReadDate(context, "date_signature");
        var publishedAt = ReadDate(context, "date_publi");
        var effectiveDates = article.Elements("VERSIONS").Elements("VERSION").Elements("LIEN_ART")
            .Where(link => (string?)link.Attribute("origine") == "LEGI" && (string?)link.Attribute("num") == "1")
            .Select(link => (string?)link.Attribute("debut")).Where(IsDocumentedDate).Distinct().ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var articleUrl = $"https://www.legifrance.gouv.fr/jorf/article_jo/{selection.ArticleId}";
        var document = new SourceDocument($"{Source}:{selection.ArticleId}:{hash}",
            "Direction de l’information légale et administrative (DILA)", "JORF – Lois et décrets",
            selection.ArticleId, articleUrl, title, clock.GetUtcNow().ToString("O"), publishedAt,
            archiveName, "Licence ouverte Etalab 2.0", hash);
        var locator = $"Article 1 · {selection.ArticleId} ({archiveName})";
        return new HistoricalRecusal(selection.Id, selection.ActNumber, selection.Role, selection.Scope,
            selection.TransferTo, signedAt, document, locator, $"https://www.legifrance.gouv.fr/jorf/id/{selection.ActId}",
            effectiveDates.Length == 1 ? effectiveDates[0] : null, passage);
    }

    private static string ReadDate(XElement context, string attribute)
    {
        var value = (string?)context.Attribute(attribute);
        return IsDocumentedDate(value)
            ? value!
            : throw new InvalidDataException($"La date {attribute} de l’article de déport est invalide.");
    }

    private static bool IsDocumentedDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        date.Year is >= 1990 and < 2999;

    private static string Normalize(string value) =>
        CollapseWhitespace(value.Replace('’', '\'')).Normalize(NormalizationForm.FormC);

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string RegisterId(string actNumber) => $"{Source}:decret:{actNumber}";

    private sealed record RecusalSelection(string ActId, string ArticleId, string ActNumber, string Role, string Scope,
        string TransferTo = "Premier ministre", string RecipientArticle = "le", string LegalBasis = "2-1",
        string ScopeSeparator = " ", string? TransferQualifier = null, bool LegacyArticleId = false)
    {
        // Les trois déports vérifiés initialement conservent les identifiants utilisés par leurs retraits.
        public string Id => LegacyArticleId ? $"{Source}:{ArticleId}" : RegisterId(ActNumber);
    }
}

internal sealed partial class JorfConnector
{
    internal static async Task<(string ArchiveName, IReadOnlyDictionary<string, byte[]> Articles)> ReadStockArticlesAsync(
        HttpClient client, IReadOnlySet<string> articleIds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var (archiveName, _) = await FindLatestStockAsync(client, timeout.Token);
        using var download = Telemetry.Activities.StartActivity("ingestion.download");
        download?.SetTag("source", RecusalConnector.Source);
        using var response = await OpenStockResponseAsync(client, ExportBaseUrl + archiveName, timeout.Token);
        if (response.Content.Headers.ContentLength is <= 0 or > MaxStockBytes)
        {
            throw new InvalidDataException("Le fichier de stock JORF a une taille invalide.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var archive = new StockReadStream(input, MaxStockBytes, timeout.Token);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new StockReadStream(gzip, MaxStockTarBytes, timeout.Token);
        using var reader = new TarReader(tar, leaveOpen: true);
        const string prefix = "jorf/global/article/JORF/ARTI/";
        var articles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (articles.Count < articleIds.Count && await reader.GetNextEntryAsync(cancellationToken: timeout.Token) is { } entry)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !entry.Name.StartsWith(prefix, StringComparison.Ordinal) ||
                !entry.Name.EndsWith(".xml", StringComparison.Ordinal))
            {
                continue;
            }

            var id = Path.GetFileNameWithoutExtension(entry.Name);
            if (!articleIds.Contains(id))
            {
                continue;
            }

            if (entry.Length is <= 0 or > 64 * 1024 || entry.DataStream is not { } entryData)
            {
                throw new InvalidDataException($"L’article JORF {id} a une taille invalide.");
            }

            var payload = new byte[(int)entry.Length];
            await entryData.ReadExactlyAsync(payload, timeout.Token);
            articles.Add(id, payload);
        }

        Telemetry.DownloadBytes.Add(archive.BytesRead, new KeyValuePair<string, object?>("source", RecusalConnector.Source));
        if (articles.Count != articleIds.Count)
        {
            throw new InvalidDataException($"Des articles de déport manquent dans le stock JORF {archiveName}.");
        }

        return (archiveName, articles);
    }
}
