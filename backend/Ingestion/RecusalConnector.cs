using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record RecusalMeasure(string Id, string ActNumber, string Role, string Scope, string TransferTo,
    string SignedAt, SourceDocument Document, string Locator, string ReferenceUrl, string? EffectiveAt);

internal sealed class RecusalConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "recusals";
    public const string RegistryUrl = "https://www.info.gouv.fr/publications-officielles/registre-de-prevention-des-conflits-dinterets";
    private const string TransferTo = "Premier ministre";
    private const string TransferIntroduction =
        "Conformément à l'article 2-1 du décret du 22 janvier 1959 susvisé, les attributions correspondantes";
    private static readonly RecusalSelection[] Selections =
    [
        new("JORFTEXT000052473212", "JORFARTI000052473216", "2025-1039",
            "Le ministre de l'Europe et des affaires étrangères",
            "ne connaît pas des actes de toute nature relatifs spécifiquement au groupe Uber ou à la société eXplain."),
        new("JORFTEXT000052473424", "JORFARTI000052473428", "2025-1042",
            "Le ministre de l'enseignement supérieur, de la recherche et de l'espace",
            "ne connaît pas des actes de toute nature relatifs à la société CNES Participations."),
        new("JORFTEXT000053626013", "JORFARTI000053626017", "2026-165",
            "Le ministre des transports",
            "ne connaît pas de toute décision concernant directement l'association « Avenir Transports ».",
            " du ministre des transports à l'égard de cette association")
    ];

    public async Task<IReadOnlyList<RecusalMeasure>> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        var articleIds = Selections.Select(selection => selection.ArticleId).ToHashSet(StringComparer.Ordinal);
        var (archiveName, articles) = await JorfConnector.ReadStockArticlesAsync(client, articleIds, cancellationToken);
        using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
        parse?.SetTag("source", Source);
        return Selections.Select(selection => ReadMeasure(selection, archiveName, articles[selection.ArticleId])).ToArray();
    }

    private RecusalMeasure ReadMeasure(RecusalSelection selection, string archiveName, byte[] payload)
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
        var articleText = Normalize(string.Join(' ', content?.DescendantNodes().OfType<XText>().Select(node => node.Value) ?? []));
        var expectedText = Normalize($"{selection.Role} {selection.Scope} {TransferIntroduction}{selection.TransferQualifier} sont exercées par le {TransferTo}.");
        if (article.Name != "ARTICLE" || (string?)common?.Element("ORIGINE") != "JORF" ||
            (string?)common?.Element("ID") != selection.ArticleId ||
            (string?)metadata?.Element("META_SPEC")?.Element("META_ARTICLE")?.Element("NUM") != "1" ||
            (string?)context?.Attribute("cid") != selection.ActId || (string?)context?.Attribute("nature") != "DECRET" ||
            (string?)context?.Attribute("num") != selection.ActNumber ||
            title is null || !title.StartsWith($"Décret n° {selection.ActNumber} du ", StringComparison.Ordinal) ||
            articleText != expectedText)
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
        return new RecusalMeasure($"{Source}:{selection.ArticleId}", selection.ActNumber, selection.Role, selection.Scope,
            TransferTo, signedAt, document, locator, $"https://www.legifrance.gouv.fr/jorf/id/{selection.ActId}",
            effectiveDates.Length == 1 ? effectiveDates[0] : null);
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
        string.Join(' ', value.Replace('’', '\'').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Normalize(NormalizationForm.FormC);

    private sealed record RecusalSelection(string ActId, string ArticleId, string ActNumber, string Role, string Scope,
        string? TransferQualifier = null);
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
