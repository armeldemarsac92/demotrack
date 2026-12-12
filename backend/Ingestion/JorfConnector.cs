using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record JorfSnapshot(
    SourceDocument Document, IReadOnlyList<JorfAct> Acts, int Texts, int Articles, JorfStockWindow? Stock, string ArchiveKey,
    DateTime EditionOrder, IReadOnlyList<JorfArticleScope>? ReplacedArticles,
    DateTimeOffset? ProviderUpdatedAt = null, IReadOnlyList<JorfTextScope>? ReplacedTexts = null,
    IReadOnlyList<JorfRemovedNominalObject>? RemovedNominalObjects = null,
    IReadOnlyList<JorfMeasureArticle>? MeasureArticles = null, int? AnalysisVersion = null);

internal sealed record JorfMeasureArticle(
    string TextId, string ArticleId, string Path, string Title, string Kind, string[] Segments,
    JorfConnector.CabinetSignature? CabinetSignature = null);

internal sealed record JorfArticleScope(string TextId, string ArticleId, DateOnly PublishedOn);
internal sealed record JorfTextScope(string TextId, DateOnly PublishedOn);

internal sealed record JorfStockWindow(string Selector, DateOnly Start, DateOnly End);

internal sealed record JorfAct(
    string Id, string JorfText, string? Nor, string Title, string Nature, string Url,
    string PublishedAt, string? SignedAt, string? Authority, string? Ministry, IReadOnlyList<JorfFact> Facts,
    IReadOnlyList<string>? GovernmentActArticleIds = null);

internal sealed record JorfFact(
    string Id, string Kind, string PersonName, string? EffectiveAt, string ArticleId, string Locator, string Excerpt,
    string? ContextLocator = null, string? ContextExcerpt = null, string? GovernmentRole = null,
    bool GovernmentActSilent = false, JorfCabinetIssuer? CabinetIssuer = null);

internal sealed partial class JorfConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "jorf";
    public const string ExportBaseUrl = "https://echanges.dila.gouv.fr/OPENDATA/JORF/";
    internal const int ExtractionVersion = 26;
    internal const int SecondmentAnalysisExtractionVersion = 29;
    internal const int AnalysisExtractionVersion = 30;
    internal const string InstitutionalMeasureKind = "institutional";
    // Version 26 only changes the daily archive reader.
    internal const int MinimumStockExtractionVersion = 25;
    private const string Dataset = "JORF – Lois et décrets";
    private const int MaxArchiveBytes = 24 * 1024 * 1024;
    private const int MaxTarBytes = 128 * 1024 * 1024;
    private const int MaxXmlBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 24_000;
    internal const int RecentPublicationDays = 30;
    private const string PersonNamePattern = @"(?<name>\p{Lu}[\p{L}\p{M}'’\-]*(?:\s+(?:(?:de|du|des|d'|d’|la|van|von)\s+)*\p{Lu}[\p{L}\p{M}'’\-]*)+)";
    private const string NamePattern = @"(?:M\.|Mme)\s+" + PersonNamePattern;
    private const string CabinetMemberRolePattern = @"(?:directeur|directrice|conseiller|conseillère|chef|cheffe|secrétaire|chargé de mission|chargée de mission|responsable|attaché|attachée|porte-parole)";
    private const string CalendarDatePattern = @"[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4}";
    private const string StateSecretaryOfficePattern = @"secrétaire d['’][ÉE]tat";
    private const string StateSecretaryPattern = @"(?:du|de la) " + StateSecretaryOfficePattern;
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public async Task<JorfSnapshot> ReadAsync(
        string archiveName, CancellationToken cancellationToken, bool captureMeasureArticles = false,
        JorfStockEdition? stockEdition = null)
    {
        ArgumentNullException.ThrowIfNull(archiveName);
        if (archiveName == "stock")
        {
            return await ReadLatestStockAsync(null, cancellationToken, stockEdition, captureMeasureArticles);
        }

        if (archiveName.StartsWith("stock:", StringComparison.Ordinal))
        {
            if (!TryStockYears(archiveName, out var firstYear, out var lastYear))
            {
                throw new ArgumentException("Indiquez des années croissantes à partir de 1990 au format stock:AAAA ou stock:AAAA-AAAA.", nameof(archiveName));
            }

            return await ReadLatestStockAsync((firstYear, lastYear), cancellationToken, stockEdition, captureMeasureArticles);
        }

        if (!TryDailyEditionOrder(archiveName, out var editionOrder))
        {
            throw new ArgumentException("Indiquez « stock », « stock:AAAA », « stock:AAAA-AAAA » ou un fichier quotidien DILA au format JORF_aaaaMMdd-HHmmss.tar.gz.", nameof(archiveName));
        }

        var archiveDate = DateOnly.FromDateTime(editionOrder);
        var url = ExportBaseUrl + archiveName;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var archive = await DownloadAsync(url, timeout.Token);

        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        var hash = Convert.ToHexStringLower(SHA256.HashData(archive.GetBuffer().AsSpan(0, (int)archive.Length)));
        archive.Position = 0;
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        using var tar = new MemoryStream();
        await CopyBoundedAsync(gzip, tar, MaxTarBytes, timeout.Token);
        tar.Position = 0;
        var parsed = await ParseAsync(tar, $"{archiveName[5..20]}/{GlobalPath}",
            new PublicationWindow(new DateOnly(1990, 1, 1), archiveDate, AllowUndatedStructure: true),
            stock: false, timeout.Token, captureMeasureArticles);
        ValidateDailyGzip(archive, tar.Length);

        return CreateSnapshot(parsed, archiveName, url, editionOrder, hash);
    }

    private JorfSnapshot CreateSnapshot(
        ParsedArchive parsed, string archiveName, string url, DateTime editionOrder, string hash, JorfStockWindow? stock = null)
    {
        var archiveDate = DateOnly.FromDateTime(editionOrder);
        var archiveKey = stock is { Selector: not "stock" }
            ? $"jorf:{hash}:year:{stock.Selector[6..]}"
            : $"jorf:{hash}";
        var document = new SourceDocument(
            $"{archiveKey}:rules:{ExtractionVersion}", "Direction de l’information légale et administrative (DILA)", Dataset,
            archiveName, url, Dataset, clock.GetUtcNow().ToString("O"), IsoDate(archiveDate),
            archiveName, "Licence ouverte Etalab 2.0", hash);
        return new JorfSnapshot(document, parsed.Acts, parsed.Texts, parsed.Articles, stock, archiveKey,
            editionOrder, parsed.ReplacedArticles, ReplacedTexts: parsed.ReplacedTexts,
            RemovedNominalObjects: parsed.RemovedNominalObjects, MeasureArticles: parsed.MeasureArticles,
            AnalysisVersion: parsed.AnalysisVersion);
    }

    internal static bool IsArchiveSelector(string selector) => selector == "stock" ||
        TryStockYears(selector, out _, out _) || TryDailyEditionOrder(selector, out _);

    internal static bool IsArticleId(string? value) => value is not null && ArticleId().IsMatch(value);

    internal static bool TryDailyEditionOrder(string archiveName, out DateTime order)
    {
        order = default;
        return ArchiveName().IsMatch(archiveName) &&
            DateTime.TryParseExact(archiveName.AsSpan(5, 15), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out order) && order.Year >= 1990;
    }

    private static bool TryStockYears(string selector, out int firstYear, out int lastYear)
    {
        var selection = StockSelection().Match(selector);
        firstYear = selection.Success ? int.Parse(selection.Groups["first"].ValueSpan, CultureInfo.InvariantCulture) : 0;
        var last = selection.Groups["last"];
        lastYear = last.Success ? int.Parse(last.ValueSpan, CultureInfo.InvariantCulture) : firstYear;
        return firstYear >= 1990 && lastYear >= firstYear;
    }

    private async Task<MemoryStream> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        using var client = clients.CreateClient(Source);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxArchiveBytes)
        {
            throw new InvalidDataException("L’archive quotidienne JORF dépasse la limite de taille.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        var archive = new MemoryStream();
        try
        {
            await CopyBoundedAsync(input, archive, MaxArchiveBytes, cancellationToken);
            Telemetry.DownloadBytes.Add(archive.Length, new KeyValuePair<string, object?>("source", Source));
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static async Task CopyBoundedAsync(
        Stream input, MemoryStream output, int maximumBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException("Le flux JORF dépasse la limite de taille.");
            }

            output.Write(buffer, 0, read);
        }
    }

    private static async Task<ParsedArchive> ParseAsync(
        Stream tar, string prefix, PublicationWindow window, bool stock, CancellationToken cancellationToken,
        bool captureMeasureArticles)
    {
        using var reader = new TarReader(tar, leaveOpen: true);
        var settings = new XmlReaderSettings
        {
            Async = !stock,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes
        };
        var structures = new Dictionary<long, TextStructure>();
        var versions = new Dictionary<string, TextVersion>(StringComparer.Ordinal);
        var statements = new Dictionary<long, ArticleStatements>();
        var replacedTexts = stock ? null : new Dictionary<string, JorfTextScope>(StringComparer.Ordinal);
        var removalManifestPath = stock ? null : prefix[..^GlobalPath.Length] + RemovalManifestName;
        HashSet<JorfRemovedNominalObject>? removedNominalObjects = null;
        var stockXmlBuffer = stock ? new byte[MaxXmlBytes] : null;
        var entries = 0;
        var textCount = 0;
        var articleCount = 0;
        var endOfDailyEntries = 0L;
        TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync(cancellationToken: cancellationToken)) is not null)
        {
            if (++entries > (stock ? MaxStockEntries : MaxEntries))
            {
                throw new InvalidDataException("L’archive JORF dépasse la limite d’entrées.");
            }

            if (!stock)
            {
                endOfDailyEntries = tar.Position;
            }

            var path = entry.Name;
            if (path == removalManifestPath)
            {
                if (removedNominalObjects is not null)
                {
                    throw new InvalidDataException("L’archive quotidienne JORF contient plusieurs manifestes de suppression.");
                }

                removedNominalObjects = await ReadRemovalManifestAsync(entry, cancellationToken);
                continue;
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(".xml", StringComparison.Ordinal))
            {
                continue;
            }

            var relativePath = path[prefix.Length..];
            var isStructure = relativePath.StartsWith("texte/struct/JORF/TEXT/", StringComparison.Ordinal);
            var isVersion = relativePath.StartsWith("texte/version/JORF/TEXT/", StringComparison.Ordinal);
            var isArticle = relativePath.StartsWith("article/JORF/ARTI/", StringComparison.Ordinal);
            if (!isStructure && !isVersion && !isArticle)
            {
                continue;
            }

            if (entry.Length is <= 0 or > MaxXmlBytes || entry.DataStream is not { } entryData)
            {
                throw new InvalidDataException("Une entrée XML JORF a une taille invalide.");
            }

            var xml = await ReadXmlAsync(entryData, (int)entry.Length, settings, stockXmlBuffer, cancellationToken);
            var common = xml.Element("META")?.Element("META_COMMUN");
            var id = Field(common, "ID");
            if (id is null || !string.Equals(Path.GetFileNameWithoutExtension(path), id, StringComparison.Ordinal) ||
                Field(common, "ORIGINE") != "JORF" || Field(common, "URL") != relativePath)
            {
                throw new InvalidDataException("L’identifiant d’une entrée XML JORF ne correspond pas à son fichier.");
            }

            if (isArticle && xml.Name == "ARTICLE" && ArticleId().IsMatch(id))
            {
                articleCount++;
                var article = ReadArticle(xml, id, path, window, retainEmpty: !stock, captureMeasureArticles);
                if (article is not null)
                {
                    if (!statements.TryAdd(NumericId(id), article))
                    {
                        throw new InvalidDataException("L’archive JORF contient des extraits d’article en double.");
                    }
                }
            }
            else if (isStructure && xml.Name == "TEXTELR" && TextId().IsMatch(id))
            {
                textCount++;
                if (stock && !MayContainRelevantStructure(xml, common, window))
                {
                    continue;
                }

                var structure = xml.Element("STRUCT");
                var links = structure?.Elements("LIEN_ART")
                    .Select(link => (string?)link.Attribute("id")).OfType<string>()
                    .Where(link => ArticleId().IsMatch(link)).Select(NumericId).Distinct().ToArray() ?? [];
                var complete = links.Length > 0 && xml.Elements("STRUCT").Count() == 1
                    && structure!.Elements().Count() == links.Length && string.IsNullOrWhiteSpace(structure.Value)
                    && structure.Elements().All(link => !link.HasElements);
                if (!structures.TryAdd(NumericId(id), new TextStructure(links, complete)))
                {
                    throw new InvalidDataException("L’archive JORF contient des structures de texte en double.");
                }
            }
            else if (isVersion && xml.Name == "TEXTE_VERSION" && TextId().IsMatch(id))
            {
                textCount++;
                var meta = xml.Element("META")?.Element("META_SPEC");
                var chronicle = meta?.Element("META_TEXTE_CHRONICLE");
                if (Field(chronicle, "CID") != id || ParsePublication(Field(chronicle, "DATE_PUBLI"), window) is not { } publication)
                {
                    continue;
                }

                if (replacedTexts?.TryAdd(id, new JorfTextScope(id, publication)) == false)
                {
                    throw new InvalidDataException("L’archive JORF contient des versions d’acte en double.");
                }

                var version = ReadVersion(xml, common, meta?.Element("META_TEXTE_VERSION"), chronicle, path, id,
                    publication, retainNonNominal: !stock);
                if (version is not null)
                {
                    if (!versions.TryAdd(id, version))
                    {
                        throw new InvalidDataException("L’archive JORF contient des versions d’acte en double.");
                    }
                }
            }
            else
            {
                throw new InvalidDataException("Le type d’une entrée XML JORF ne correspond pas à son fichier.");
            }
        }

        if (!stock)
        {
            ValidateDailyTar((MemoryStream)tar, endOfDailyEntries);
        }
        if (textCount == 0 && articleCount == 0 && removedNominalObjects is not { Count: > 0 })
        {
            throw new InvalidDataException("L’archive ne contient aucun fichier JORF attendu.");
        }

        var acts = new List<JorfAct>();
        var measureArticles = new List<JorfMeasureArticle>();
        var replacedArticles = stock ? null : new List<JorfArticleScope>();
        foreach (var (id, version) in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!structures.TryGetValue(NumericId(id), out var structure))
            {
                continue;
            }

            var facts = new List<JorfFact>();
            var hasMeasureArticle = false;
            var governmentActSilent = version.GovernmentAppointment && structure.Complete;
            foreach (var articleId in structure.ArticleIds)
            {
                if (!statements.TryGetValue(articleId, out var article) || article.TextId != id ||
                    article.PublishedAt != version.PublishedAt || article.Nature != version.Nature || article.Nor != version.Nor)
                {
                    governmentActSilent = false;
                    continue;
                }

                governmentActSilent &= article.GovernmentTitle == version.Title && article.SignedAt == version.SignedAt
                    && article.GovernmentArticleSilent;

                // A matched publisher article can replace earlier observations even when its act leaves nominal scope.
                if (replacedArticles is not null && (article.PublisherSignedAt == version.PublisherSignedAt ||
                    (article.SignedAt is not null && article.SignedAt == version.SignedAt)))
                {
                    replacedArticles.Add(new JorfArticleScope(id, FormatArticleId(articleId), version.PublishedAt));
                }

                if (version.ExtractsFacts && article.SignedAt == version.SignedAt &&
                    (version.GovernmentAppointment ? article.GovernmentTitle == version.Title : article.GovernmentTitle is null) &&
                    (version.AdditionalMeasure ? article.AdditionalMeasureTitle == version.Title : article.AdditionalMeasureTitle is null))
                {
                    var cabinetTitleMatches = article.CabinetTitle is null || SameCabinetText(article.CabinetTitle, version.Title);
                    var institutionalArticle = article.MeasureArticle is { Kind: InstitutionalMeasureKind } candidate ? candidate : null;
                    if (institutionalArticle is not null)
                    {
                        if (!version.PrimeMinisterCabinetComposition && institutionalArticle.Title == version.Title)
                        {
                            measureArticles.Add(institutionalArticle with
                            {
                                CabinetSignature = cabinetTitleMatches ? version.CabinetSignature : null
                            });
                            hasMeasureArticle = true;
                            continue;
                        }
                    }
                    else if (article.MeasureArticle is { } measureArticle)
                    {
                        measureArticles.Add(measureArticle);
                        hasMeasureArticle = true;
                    }

                    IEnumerable<JorfFact>? articleFacts = version.PrimeMinisterCabinetComposition ? article.PrimeMinisterCabinetFacts : article.Facts;
                    if (institutionalArticle is not null && !version.PrimeMinisterCabinetComposition)
                    {
                        articleFacts = ReadInstitutionalFacts(institutionalArticle.ArticleId, institutionalArticle.Path,
                            institutionalArticle.Segments).DistinctBy(fact => fact.Id);
                    }

                    if (articleFacts is not null && (!version.PrimeMinisterCabinetComposition || cabinetTitleMatches))
                    {
                        facts.AddRange(version.CabinetSignature is { } signature && cabinetTitleMatches
                            ? articleFacts.Select(fact => WithCabinetIssuer(fact, signature))
                            : articleFacts);
                    }
                }
            }

            if (facts.Count > 0 || hasMeasureArticle)
            {
                string[]? governmentActArticleIds = null;
                if (governmentActSilent)
                {
                    governmentActArticleIds = structure.ArticleIds.Select(FormatArticleId).ToArray();
                    for (var index = 0; index < facts.Count; index++)
                    {
                        facts[index] = facts[index] with { GovernmentActSilent = facts[index].EffectiveAt is null };
                    }
                }

                acts.Add(new JorfAct($"jorf:act:{id}", id, version.Nor, version.Title, version.Nature,
                    $"https://www.legifrance.gouv.fr/jorf/id/{id}", IsoDate(version.PublishedAt),
                    version.SignedAt is { } signedAt ? IsoDate(signedAt) : null,
                    version.Authority, version.Ministry, facts, governmentActArticleIds));
            }
        }

        return new ParsedArchive(acts, textCount, articleCount, replacedArticles, replacedTexts?.Values.ToArray(),
            removedNominalObjects?.ToArray(), measureArticles,
            captureMeasureArticles ? AnalysisExtractionVersion : SecondmentAnalysisExtractionVersion);
    }

    private static string FormatArticleId(long id) => FormattableString.Invariant($"JORFARTI{id:D12}");

    private static async Task<XElement> ReadXmlAsync(
        Stream entryData, int length, XmlReaderSettings settings, byte[]? stockBuffer, CancellationToken cancellationToken)
    {
        if (stockBuffer is not null)
        {
            await entryData.ReadExactlyAsync(stockBuffer.AsMemory(0, length), cancellationToken);
            using var xml = new MemoryStream(stockBuffer, 0, length, writable: false);
            using var bufferedReader = XmlReader.Create(xml, settings);
            return XElement.Load(bufferedReader, LoadOptions.PreserveWhitespace);
        }

        using var dailyReader = XmlReader.Create(entryData, settings);
        return await XElement.LoadAsync(dailyReader, LoadOptions.PreserveWhitespace, cancellationToken);
    }

    private static bool MayContainRelevantStructure(XElement structure, XElement? common, PublicationWindow window)
    {
        if (Field(common, "NATURE") is not (null or "ARRETE" or "DECRET" or "DECISION"))
        {
            return false;
        }

        var chronicle = structure.Element("META")?.Element("META_SPEC")?.Element("META_TEXTE_CHRONICLE");
        return DateOnly.TryParseExact(Field(chronicle, "DATE_PUBLI"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var publication) ? window.Includes(publication) : window.AllowUndatedStructure;
    }

    private static TextVersion? ReadVersion(XElement version, XElement? common, XElement? details, XElement? chronicle,
        string path, string id, DateOnly publishedAt, bool retainNonNominal)
    {
        var fullTitle = Field(details, "TITREFULL");
        var title = fullTitle ?? Field(details, "TITRE");
        var nature = Field(common, "NATURE");
        if (nature is null || title is null)
        {
            return null;
        }

        var governmentAct = ReadGovernmentAct(nature, title);
        var additionalMeasure = ReadAdditionalMeasureKind(title) is not null;
        var metadataDate = Field(chronicle, "DATE_TEXTE");
        var publisherSignedAt = ParseDate(metadataDate);
        var primeMinisterCabinetComposition = nature == "ARRETE" && fullTitle is { Length: <= 700 }
            && publisherSignedAt is { } cabinetSignedAt
            && IsPrimeMinisterCabinetCompositionTitle(Whitespace().Replace(fullTitle, " "), cabinetSignedAt);
        var extractsFacts = nature is ("ARRETE" or "DECRET" or "DECISION") && title.Length <= 700 &&
            !ExcludedScope().IsMatch(title)
            && (governmentAct is not null || additionalMeasure || primeMinisterCabinetComposition || ActTitle().IsMatch(title));
        if (!retainNonNominal && !extractsFacts)
        {
            return null;
        }

        var signedAt = governmentAct is { } appointment
            ? ReadGovernmentSignature(appointment, title, metadataDate, publishedAt)
            : publisherSignedAt;
        if (governmentAct is not null && signedAt is null)
        {
            if (!retainNonNominal)
            {
                return null;
            }

            extractsFacts = false;
        }

        var cabinetSignature = extractsFacts && nature == "ARRETE" && fullTitle is not null
            && details?.Elements("TITREFULL").Skip(1).Any() == false
            && signedAt is { } signature && signature <= publishedAt
            ? ReadCabinetIssuer(version, path, id, fullTitle, signature)
            : null;
        return new TextVersion(title, nature, Field(chronicle, "NOR"), publishedAt,
            publisherSignedAt, signedAt, Field(details, "AUTORITE"), Field(details, "MINISTERE"),
            governmentAct is not null, additionalMeasure, primeMinisterCabinetComposition, extractsFacts, cabinetSignature);
    }

    private static ArticleStatements? ReadArticle(XElement article, string id, string path, PublicationWindow window,
        bool retainEmpty, bool captureMeasureArticles)
    {
        var context = article.Element("CONTEXTE")?.Element("TEXTE");
        var textId = Attribute(context, "cid");
        var nature = Attribute(context, "nature");
        var publishedAt = ParsePublication(Attribute(context, "date_publi"), window);
        var content = article.Element("BLOC_TEXTUEL")?.Element("CONTENU");
        if (textId is null || !TextId().IsMatch(textId) || nature is null || publishedAt is null || content is null)
        {
            return null;
        }

        var nominalNature = nature is "ARRETE" or "DECRET" or "DECISION";
        if (!retainEmpty && !nominalNature)
        {
            return null;
        }

        var title = context?.Elements("TITRE_TXT")
            .FirstOrDefault(element => Attribute(element, "id_txt") == textId)?.Value.Trim();
        var governmentAct = ReadGovernmentAct(nature, title);
        var metadataDate = Attribute(context, "date_signature");
        var publisherSignedAt = ParseDate(metadataDate);
        var signedAt = governmentAct is { } appointment
            ? ReadGovernmentSignature(appointment, title!, metadataDate, publishedAt.Value, article: true)
            : publisherSignedAt;
        var additionalMeasure = ReadAdditionalMeasureKind(title);
        JorfMeasureArticle? measureArticle = null;
        List<JorfFact>? facts = null;
        List<JorfFact>? primeMinisterCabinetFacts = null;
        var governmentArticleSilent = false;
        if (nominalNature && (governmentAct is null || signedAt is not null))
        {
            var excerpts = ArticleLines(content);
            if (additionalMeasure is not null && (captureMeasureArticles || additionalMeasure == ContinuedSecondment))
            {
                measureArticle = new JorfMeasureArticle(textId, id, path, title!, additionalMeasure, excerpts);
            }

            governmentArticleSilent = governmentAct is not null && GovernmentArticleIsSilent(article, content, excerpts);
            var primeMinisterCabinetComposition = nature == "ARRETE" && title is { Length: <= 700 }
                && signedAt is { } cabinetSignedAt
                && IsPrimeMinisterCabinetCompositionTitle(Whitespace().Replace(title, " "), cabinetSignedAt);
            if (captureMeasureArticles && additionalMeasure is null && governmentAct is null && !primeMinisterCabinetComposition
                && title is { Length: <= 700 } && ActTitle().IsMatch(title) && !ExcludedScope().IsMatch(title))
            {
                measureArticle = new JorfMeasureArticle(textId, id, path, title, InstitutionalMeasureKind, excerpts);
            }

            if (nature == "ARRETE" && (title is null || primeMinisterCabinetComposition))
            {
                primeMinisterCabinetFacts = ReadPrimeMinisterCabinetFacts(id, path, excerpts);
            }

            if (!primeMinisterCabinetComposition)
            {
                facts = governmentAct switch
                {
                    GovernmentAct.Composition => ReadGovernmentFacts(id, path, excerpts),
                    GovernmentAct.PrimeMinisterAppointment => ReadPrimeMinisterAppointment(id, path, excerpts),
                    _ when measureArticle is not null => null,
                    _ when additionalMeasure == SignatureDelegation => ReadSignatureDelegationFacts(id, path, excerpts),
                    _ => ReadInstitutionalFacts(id, path, excerpts)
                };
            }
        }

        return !retainEmpty && governmentAct is null && facts is not { Count: > 0 } && primeMinisterCabinetFacts is null &&
            measureArticle is null
            ? null
            : new ArticleStatements(textId, nature, Attribute(context, "nor"), publishedAt.Value,
                publisherSignedAt, signedAt, facts?.DistinctBy(fact => fact.Id).ToArray() ?? [],
                governmentAct is null ? null : title, additionalMeasure is null ? null : title, governmentArticleSilent,
                nature == "ARRETE" && (primeMinisterCabinetFacts is not null || measureArticle?.Kind == InstitutionalMeasureKind
                    || facts?.Any(fact => fact.Kind == "nomination") == true)
                    ? ReadCabinetArticleTitle(context!, textId) : null,
                primeMinisterCabinetFacts?.DistinctBy(fact => fact.Id).ToArray(), measureArticle);
    }

    internal static List<JorfFact> ReadInstitutionalFacts(string id, string path, string[] excerpts)
    {
        var facts = new List<JorfFact>();
        (string Excerpt, string Locator, string? EffectiveAt)? cabinet = null;
        for (var index = 0; index < excerpts.Length; index++)
        {
            var excerpt = Whitespace().Replace(excerpts[index], " ").Trim();
            if (excerpt.Length is < 20 or > 700 || ExcludedScope().IsMatch(excerpt))
            {
                cabinet = null;
                continue;
            }

            if (CollectiveCabinetHeading().IsMatch(excerpt))
            {
                cabinet = (excerpt, ArticleLocator(path, id, index), ReadCabinetEffectiveDate(excerpt));
                continue;
            }

            var match = Appointment().Match(excerpt);
            var kind = "nomination";
            if (!match.Success)
            {
                match = EndOfOffice().Match(excerpt);
                kind = "fin_fonctions";
            }

            if (match.Success)
            {
                cabinet = null;
                if (InstitutionalRole().IsMatch(match.Groups["role"].Value))
                {
                    facts.Add(CreateFact(id, path, index, kind, match.Groups["name"].Value, excerpt,
                        ReadEffectiveDate(excerpt)));
                }

                continue;
            }

            if (cabinet is { } heading)
            {
                var member = CollectiveCabinetMember().Match(excerpt);
                if (member.Success && !OtherCabinetSubject().IsMatch(member.Groups["role"].Value) &&
                    !CompoundDecision().IsMatch(excerpt))
                {
                    facts.Add(CreateFact(id, path, index, "nomination", member.Groups["name"].Value, excerpt,
                        ReadCabinetEffectiveDate(excerpt, heading.EffectiveAt), heading.Locator, heading.Excerpt));
                    continue;
                }

                cabinet = null;
            }
        }

        return facts;
    }

    private static JorfFact CreateFact(string id, string path, int index, string kind, string name, string excerpt,
        string? effectiveAt, string? contextLocator = null, string? contextExcerpt = null, string? governmentRole = null,
        int? lastIndex = null)
    {
        var statement = contextExcerpt is null ? excerpt : $"{contextExcerpt}\n{excerpt}";
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}\n{kind}\n{statement}")));
        return new JorfFact($"jorf:fact:{key}", kind, name, effectiveAt, id,
            ArticleLocator(path, id, index, lastIndex), excerpt, contextLocator, contextExcerpt, governmentRole);
    }

    private static string ArticleLocator(string path, string id, int index, int? lastIndex = null) =>
        lastIndex > index
            ? $"{path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segments {index + 1}–{lastIndex + 1} ({id})"
            : $"{path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment {index + 1} ({id})";

    private static string[] ArticleLines(XElement content)
    {
        var text = new StringBuilder();
        foreach (var node in content.DescendantNodes())
        {
            if (node is XText value)
            {
                text.Append(value.Value.Replace('\r', ' ').Replace('\n', ' '));
            }
            else if (node is XElement element && element.Name.LocalName is "p" or "div" or "br" or "li")
            {
                text.Append('\n');
            }
        }

        return text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string? ReadEffectiveDate(string excerpt)
    {
        var dates = EffectiveDate().Matches(excerpt);
        if (dates.Count != 1 || CompoundDecision().IsMatch(excerpt))
        {
            return null;
        }

        return ParseFrenchDate(dates[0].Groups["date"].Value) is { } effectiveAt ? IsoDate(effectiveAt) : null;
    }

    private static DateOnly? ParseFrenchDate(string value) =>
        DateOnly.TryParseExact(value.Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy", French,
            DateTimeStyles.None, out var date) ? date : null;

    private static string? ReadCabinetEffectiveDate(string excerpt, string? headingEffectiveAt = null) =>
        CabinetDateMention().Count(excerpt) switch
        {
            // An unparseable individual date also takes precedence over the shared date.
            0 => headingEffectiveAt,
            1 => ReadEffectiveDate(excerpt),
            _ => null
        };

    private static DateOnly? ParsePublication(string? value, PublicationWindow window)
    {
        var date = ParseDate(value);
        return date is { } publication && window.Includes(publication) ? publication : null;
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        date.Year is >= 1990 and < 2999 ? date : null;

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static long NumericId(string id) => long.Parse(id.AsSpan(8), CultureInfo.InvariantCulture);

    private static string? Field(XElement? element, string name) =>
        element?.Element(name)?.Value.Trim() is { Length: > 0 } value ? value : null;

    private static string? Attribute(XElement? element, string name) =>
        ((string?)element?.Attribute(name))?.Trim() is { Length: > 0 } value ? value : null;

    private sealed record TextVersion(
        string Title, string Nature, string? Nor, DateOnly PublishedAt, DateOnly? PublisherSignedAt, DateOnly? SignedAt,
        string? Authority, string? Ministry, bool GovernmentAppointment, bool AdditionalMeasure,
        bool PrimeMinisterCabinetComposition, bool ExtractsFacts, CabinetSignature? CabinetSignature);

    private readonly record struct TextStructure(long[] ArticleIds, bool Complete);

    private sealed record ArticleStatements(
        string TextId, string Nature, string? Nor, DateOnly PublishedAt, DateOnly? PublisherSignedAt, DateOnly? SignedAt,
        IReadOnlyList<JorfFact> Facts, string? GovernmentTitle, string? AdditionalMeasureTitle, bool GovernmentArticleSilent,
        string? CabinetTitle, IReadOnlyList<JorfFact>? PrimeMinisterCabinetFacts, JorfMeasureArticle? MeasureArticle);

    private sealed record ParsedArchive(IReadOnlyList<JorfAct> Acts, int Texts, int Articles,
        IReadOnlyList<JorfArticleScope>? ReplacedArticles, IReadOnlyList<JorfTextScope>? ReplacedTexts,
        IReadOnlyList<JorfRemovedNominalObject>? RemovedNominalObjects, IReadOnlyList<JorfMeasureArticle> MeasureArticles,
        int AnalysisVersion);

    private readonly record struct PublicationWindow(DateOnly Start, DateOnly End, bool AllowUndatedStructure)
    {
        public static PublicationWindow Recent(DateOnly archiveDate) =>
            new(archiveDate.AddDays(-RecentPublicationDays), archiveDate, AllowUndatedStructure: true);

        public bool Includes(DateOnly date) => date >= Start && date <= End;
    }

    [GeneratedRegex(@"\Astock:(?<first>[0-9]{4})(?:-(?<last>[0-9]{4}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex StockSelection();

    [GeneratedRegex(@"\AJORF_[0-9]{8}-[0-9]{6}\.tar\.gz\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveName();

    [GeneratedRegex(@"\AJORFTEXT[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TextId();

    [GeneratedRegex(@"\AJORFARTI[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArticleId();

    [GeneratedRegex(@"\b(?:portant (?:nomination|cessation de fonctions)|mettant fin aux fonctions)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActTitle();

    [GeneratedRegex(@"\b(?:naturalisations?|nationalité|médaille|décoration|Légion d['’]honneur|ordre national du Mérite|officiers? publics? ou ministériels?|notaires?|offices? notariaux)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExcludedScope();

    [GeneratedRegex(@"\b(?:cour d['’]appel|cour de cassation|tribunal administratif|tribunal judiciaire|Conseil d['’][ÉE]tat|Cour des comptes|ARCOM|Société des grands projets|cabinet (?:du (?:Premier ministre|ministre)|de la ministre|" +
        StateSecretaryPattern + @"(?=\z|[\s,.;:]))|préf(?:et|ète)(?: du | de | des |,)|rect(?:eur|rice) (?:de |d['’])|administration centrale|services déconcentrés|(?:délégué|directeur|directrice) interministériel(?:le)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstitutionalRole();

    [GeneratedRegex(@"\A" + NamePattern + @"(?:, .+?,)? est nommé(?:e)?(?:, sur proposition [^,]+,)?\s+(?<role>\S.+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Appointment();

    [GeneratedRegex(@"\A(?:" + NamePattern + @"(?:, .+?,)? est déchargé(?:e)? de ses fonctions de (?<role>\S.+)|Il est mis fin(?:, à sa demande,)? aux fonctions de " +
        NamePattern + @"(?:,\s+|\s+)(?<role>\S.+))", RegexOptions.CultureInvariant)]
    private static partial Regex EndOfOffice();

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet (?:du Premier ministre(?:,? à compter du " + CalendarDatePattern +
        @")?|(?:du ministre|de la ministre)(?: [^:;.!?]+)?|" + StateSecretaryPattern + @"(?:,? [^:;.!?]+)?) *:\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CollectiveCabinetHeading();

    [GeneratedRegex(@"\A" + NamePattern + @", (?:en qualité de )?(?<role>" + CabinetMemberRolePattern + @"\b[^;.!?]*?)[.;]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CollectiveCabinetMember();

    [GeneratedRegex(@"\b(?:M\.|Mme\b|Mlle\b|Monsieur\b|Madame\b|en remplacement de\b|en succession de\b|en lieu et place de\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherCabinetSubject();

    [GeneratedRegex(@"\bà compter du (?<date>" + CalendarDatePattern + @")\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EffectiveDate();

    [GeneratedRegex(@"\b(?:à compter(?: du " + CalendarDatePattern + @")?|à partir|avec effet|" + CalendarDatePattern +
        @"|[0-9]{1,2}(?:er)? (?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)" +
        @"|[0-9]{1,2}/[0-9]{1,2}/[0-9]{2,4}|[0-9]{4}-[0-9]{2}-[0-9]{2})\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetDateMention();

    [GeneratedRegex(@"\b(?:et chargé(?:e)? des fonctions|et nommé(?:e)?|jusqu['’]au)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CompoundDecision();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
