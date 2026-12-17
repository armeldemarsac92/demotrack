using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record JorfSnapshot(
    SourceDocument Document, IReadOnlyList<JorfAct> Acts, int Texts, int Articles, JorfStockWindow? Stock, string ArchiveKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ProviderUpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JorfArticleScope>? ReplacedArticles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JorfTextScope>? ReplacedTexts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JorfRemovedNominalObject>? RemovedNominalObjects = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JorfAttributionProof>? AttributionProofs { get; init; }
}

internal sealed record JorfArticleScope(string TextId, string ArticleId, DateOnly PublishedOn)
{
    [JsonIgnore]
    public string[]? Segments { get; init; }

    [JsonIgnore]
    public string? Title { get; init; }

    [JsonIgnore]
    public string? Path { get; init; }

    [JsonIgnore]
    public JorfConnector.StockCabinetEvidence? Issuer { get; init; }
}

internal sealed record JorfTextScope(string TextId, DateOnly PublishedOn,
    [property: JsonIgnore] string? Title = null, DateOnly? SignedOn = null, string? Nor = null,
    [property: JsonIgnore] string? Issuer = null);

internal sealed record JorfStockWindow(string Selector, DateOnly Start, DateOnly End);

internal sealed record JorfAct(
    string Id, string JorfText, string? Nor, string Title, string Nature, string Url,
    string PublishedAt, string? SignedAt, string? Authority, string? Ministry, IReadOnlyList<JorfFact> Facts)
{
    [JsonIgnore]
    public IReadOnlyList<JorfArticleScope>? Readings { get; init; }
}

internal sealed record JorfFact(
    string Id, string Kind, string PersonName, string? EffectiveAt, string ArticleId, string Locator, string Excerpt,
    string? ContextLocator = null, string? ContextExcerpt = null, string? GovernmentRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExtractedRoleTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JorfCabinetArticle? Cabinet = null);

internal sealed partial class JorfConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "jorf";
    public const string ExportBaseUrl = "https://echanges.dila.gouv.fr/OPENDATA/JORF/";
    internal const int ExtractionVersion = 8;
    private const string Dataset = "JORF – Lois et décrets";
    private const int MaxArchiveBytes = 24 * 1024 * 1024;
    private const int MaxTarBytes = 128 * 1024 * 1024;
    private const int MaxXmlBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 24_000;
    internal const int RecentPublicationDays = 30;
    private const string StockArticlesPrefix = "stock:articles:";
    private const string NamePattern = @"(?:M\.|Mme)\s+(?<name>\p{Lu}[\p{L}\p{M}'’\-]*(?:\s+(?:(?:de|du|des|d'|d’|la|van|von)\s+)*\p{Lu}[\p{L}\p{M}'’\-]*)+)";
    private const string StateSecretaryPattern = @"(?:du|de la) secrétaire d['’][ÉE]tat";
    private const string CalendarDatePattern = @"[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4}";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public async Task<JorfSnapshot> ReadAsync(string archiveName, CancellationToken cancellationToken,
        IReadOnlySet<string>? articles = null)
    {
        ArgumentNullException.ThrowIfNull(archiveName);
        if (archiveName == "stock")
        {
            return await ReadLatestStockAsync(null, cancellationToken, articles);
        }

        if (archiveName.StartsWith("stock:", StringComparison.Ordinal))
        {
            if (!TryStockYears(archiveName, out var firstYear, out var lastYear))
            {
                throw new ArgumentException("Indiquez des années croissantes à partir de 1990 au format stock:AAAA ou stock:AAAA-AAAA.", nameof(archiveName));
            }

            return await ReadLatestStockAsync((firstYear, lastYear), cancellationToken, articles);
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
        ValidateDailyGzip(archive, tar.Length);
        tar.Position = 0;
        var parsed = await ParseAsync(tar, $"{archiveName[5..20]}/{GlobalPath}",
            new PublicationWindow(new DateOnly(1990, 1, 1), archiveDate, AllowUndatedStructure: true),
            stock: false, timeout.Token, articles);
        return CreateSnapshot(parsed, archiveName, url, archiveDate, hash);
    }

    internal static bool IsArchiveSelector(string selector) => selector == "stock" ||
        TryStockYears(selector, out _, out _) || TryDailyEditionOrder(selector, out _) ||
        ReadStockArticleSelection(selector) is not null;

    internal static string[]? ReadStockArticleSelection(string selector)
    {
        if (!selector.StartsWith(StockArticlesPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var ids = selector[StockArticlesPrefix.Length..].Split(',');
        return ids.All(ArticleId().IsMatch) ? ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : null;
    }

    private static bool TryStockYears(string selector, out int firstYear, out int lastYear)
    {
        var selection = StockSelection().Match(selector);
        firstYear = selection.Success ? int.Parse(selection.Groups["first"].ValueSpan, CultureInfo.InvariantCulture) : 0;
        var last = selection.Groups["last"];
        lastYear = last.Success ? int.Parse(last.ValueSpan, CultureInfo.InvariantCulture) : firstYear;
        return firstYear >= 1990 && lastYear >= firstYear;
    }

    private JorfSnapshot CreateSnapshot(
        ParsedArchive parsed, string archiveName, string url, DateOnly archiveDate, string hash, JorfStockWindow? stock = null)
    {
        var archiveKey = stock is { Selector: not "stock" }
            ? $"jorf:{hash}:year:{stock.Selector[6..]}"
            : $"jorf:{hash}";
        var document = new SourceDocument(
            $"{archiveKey}:rules:{ExtractionVersion}", "Direction de l’information légale et administrative (DILA)", Dataset,
            archiveName, url, Dataset, clock.GetUtcNow().ToString("O"), IsoDate(archiveDate),
            archiveName, "Licence ouverte Etalab 2.0", hash);
        return new JorfSnapshot(document, parsed.Acts, parsed.Texts, parsed.Articles, stock, archiveKey,
            ReplacedArticles: parsed.ReplacedArticles, ReplacedTexts: parsed.ReplacedTexts,
            RemovedNominalObjects: parsed.RemovedNominalObjects)
        {
            AttributionProofs = parsed.AttributionProofs
        };
    }

    internal static bool TryDailyEditionOrder(string archiveName, out DateTime order)
    {
        order = default;
        return ArchiveName().IsMatch(archiveName) &&
            DateTime.TryParseExact(archiveName.AsSpan(5, 15), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out order) && order.Year >= 1990;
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
        IReadOnlySet<string>? articles, bool captureAttributions = false)
    {
        using var reader = new TarReader(tar, leaveOpen: true);
        var settings = new XmlReaderSettings
        {
            Async = !stock,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes
        };
        var structures = new Dictionary<long, long[]>();
        var versions = new Dictionary<string, TextVersion>(StringComparer.Ordinal);
        var statements = new Dictionary<long, ArticleStatements>();
        var readingArticles = articles is { Count: > 0 } ? new Dictionary<long, ArticleReading?>() : null;
        var readingStructures = readingArticles is null ? null : new Dictionary<long, ReadingStructure>();
        var retention = stock ? new StockRetention() : null;
        var attributions = captureAttributions ? new AttributionArchive(window, retention!) : null;
        var stockXmlBuffer = stock ? new byte[MaxXmlBytes] : null;
        var replacedTexts = stock ? null : new Dictionary<string, JorfTextScope>(StringComparer.Ordinal);
        var removalManifestPath = stock ? null : prefix[..^GlobalPath.Length] + RemovalManifestName;
        HashSet<JorfRemovedNominalObject>? removedNominalObjects = null;
        var endOfDailyEntries = 0L;
        var entries = 0;
        var textCount = 0;
        var articleCount = 0;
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
                if (attributions is not null)
                {
                    attributions.ObserveArticle(xml, common!, id, path);
                    continue;
                }

                var wantReading = readingArticles is not null && articles!.Contains(id);
                var article = ReadArticle(xml, id, path, window, stock, wantReading, out var reading);
                if (wantReading && readingArticles is not null)
                {
                    var articleId = NumericId(id);
                    if (readingArticles.TryAdd(articleId, reading))
                    {
                        retention?.Add(96 + (reading?.RetainedBytes ?? 0));
                    }
                    else
                    {
                        // A repeated source identifier cannot attest one exact document.
                        readingArticles[articleId] = null;
                    }
                }

                if (article is not null)
                {
                    retention?.Add(article.RetainedBytes);
                    if (!statements.TryAdd(NumericId(id), article))
                    {
                        throw new InvalidDataException("L’archive JORF contient des extraits d’article en double.");
                    }
                }
            }
            else if (isStructure && xml.Name == "TEXTELR" && TextId().IsMatch(id))
            {
                textCount++;
                if (attributions is not null)
                {
                    attributions.ObserveStructure(xml, common!, id, path);
                    continue;
                }

                if (stock && !MayContainRelevantStructure(xml, common, window))
                {
                    continue;
                }

                var articleLinks = xml.Element("STRUCT")?.Elements("LIEN_ART")
                    .Select(link => (string?)link.Attribute("id")).OfType<string>()
                    .Where(link => ArticleId().IsMatch(link));
                var links = articleLinks?.Select(NumericId).Distinct().ToArray() ?? [];
                retention?.Add(128 + (long)sizeof(long) * links.Length);
                var structureId = NumericId(id);
                if (!structures.TryAdd(structureId, links))
                {
                    throw new InvalidDataException("L’archive JORF contient des structures de texte en double.");
                }

                if (readingStructures is not null && articleLinks?.Any(articles!.Contains) == true &&
                    ReadReadingStructure(xml, id, common) is { } readingStructure)
                {
                    retention?.Add(readingStructure.RetainedBytes);
                    readingStructures.Add(structureId, readingStructure);
                }
            }
            else if (isVersion && xml.Name == "TEXTE_VERSION" && TextId().IsMatch(id))
            {
                textCount++;
                if (attributions is not null)
                {
                    attributions.ObserveVersion(xml, common!, id, path);
                    continue;
                }

                var meta = xml.Element("META")?.Element("META_SPEC");
                var chronicle = meta?.Element("META_TEXTE_CHRONICLE");
                if (Field(chronicle, "CID") != id ||
                    ParsePublication(Field(chronicle, "DATE_PUBLI"), window) is not { } publication)
                {
                    continue;
                }

                var version = ReadVersion(xml, common, meta?.Element("META_TEXTE_VERSION"), chronicle,
                    path, id, publication, stock, readingArticles is not null);
                if (replacedTexts?.TryAdd(id, new JorfTextScope(id, publication, version?.Title,
                    version?.SignedAt, version?.Nor, version?.Cabinet is { } issuer
                        ? CabinetLine(issuer.AuthorityExcerpt + " " + issuer.SignatureExcerpt) : null)) == false)
                {
                    throw new InvalidDataException("L’archive JORF contient des versions d’acte en double.");
                }

                if (version is not null)
                {
                    retention?.Add(version.RetainedBytes);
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

        if (attributions is not null)
        {
            return new ParsedArchive([], textCount, articleCount, null, null, null,
                attributions.ReadProofs(cancellationToken));
        }

        var acts = new List<JorfAct>();
        var replacedArticles = stock ? null : new List<JorfArticleScope>();
        foreach (var (id, version) in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var structureId = NumericId(id);
            if (!structures.TryGetValue(structureId, out var articleIds))
            {
                continue;
            }

            var facts = new List<JorfFact>();
            List<JorfArticleScope>? readings = null;
            var readVersion = version.ReadingEligible && readingStructures is not null &&
                readingStructures.TryGetValue(structureId, out var structure) && structure.Matches(version);
            foreach (var articleId in articleIds)
            {
                if (readVersion && readingArticles!.TryGetValue(articleId, out var reading) &&
                    reading is not null && reading.Matches(id, version))
                {
                    retention?.Add(96);
                    (readings ??= []).Add(new JorfArticleScope(id, reading.ArticleId, version.PublishedAt)
                    {
                        Segments = reading.Segments,
                        Title = version.Title,
                        Path = reading.Path,
                        Issuer = CabinetTitlesMatch(reading.Title, version.Title) ? version.Cabinet : null
                    });
                }

                if (!statements.TryGetValue(articleId, out var article) || article.TextId != id ||
                    article.PublishedAt != version.PublishedAt || article.Nature != version.Nature || article.Nor != version.Nor)
                {
                    continue;
                }

                if (replacedArticles is not null && (article.PublisherSignedAt == version.PublisherSignedAt ||
                    (article.SignedAt is not null && article.SignedAt == version.SignedAt)))
                {
                    replacedArticles.Add(new JorfArticleScope(id, FormattableString.Invariant($"JORFARTI{articleId:D12}"),
                        version.PublishedAt)
                    {
                        Segments = article.Segments?.Select(CabinetLine).ToArray(),
                        Title = version.Title
                    });
                }

                if (!version.ExtractsFacts || article.SignedAt != version.SignedAt ||
                    (version.GovernmentAppointment ? article.GovernmentTitle != version.Title : article.GovernmentTitle is not null) ||
                    (version.AdditionalMeasure ? article.AdditionalMeasureTitle != version.Title : article.AdditionalMeasureTitle is not null) ||
                    (version.PrimeMinisterCabinet && !CabinetTitlesMatch(article.CabinetTitle, version.Title)))
                {
                    continue;
                }

                if (version.Cabinet is { } evidence && CabinetTitlesMatch(article.CabinetTitle, version.Title))
                {
                    foreach (var fact in article.Facts)
                    {
                        var attested = evidence.Attest(fact, id, version.Title, version.PublishedAt, version.SignedAt);
                        if (attested.Cabinet is not null)
                            retention?.Add(336 + 2L * attested.ExtractedRoleTitle!.Length);
                        facts.Add(attested);
                    }
                }
                else
                {
                    facts.AddRange(article.Facts);
                }
            }

            if (facts.Count > 0 || readings is not null)
            {
                retention?.Add(512 + (long)IntPtr.Size * facts.Capacity);
                if (readings is not null)
                {
                    retention?.Add(48 + (long)IntPtr.Size * readings.Capacity);
                }

                acts.Add(new JorfAct($"jorf:act:{id}", id, version.Nor, version.Title, version.Nature,
                    $"https://www.legifrance.gouv.fr/jorf/id/{id}", IsoDate(version.PublishedAt),
                    version.SignedAt is { } signedAt ? IsoDate(signedAt) : null,
                    version.Authority, version.Ministry, facts)
                {
                    Readings = readings
                });
            }
        }

        return new ParsedArchive(acts, textCount, articleCount, replacedArticles, replacedTexts?.Values.ToArray(),
            removedNominalObjects?.ToArray());
    }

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

    private static ReadingStructure? ReadReadingStructure(XElement structure, string id, XElement? common)
    {
        var meta = structure.Element("META");
        var spec = meta?.Element("META_SPEC");
        var chronicle = spec?.Element("META_TEXTE_CHRONICLE");
        if (!HasUniqueFields(structure, "META", "STRUCT") || !HasUniqueFields(meta, "META_COMMUN", "META_SPEC") ||
            !HasUniqueFields(common, "ID", "ORIGINE", "URL", "NATURE") || !HasUniqueFields(spec, "META_TEXTE_CHRONICLE") ||
            !HasUniqueFields(chronicle, "CID", "DATE_PUBLI", "DATE_TEXTE", "NOR") ||
            Field(chronicle, "CID") is { } cid && cid != id)
        {
            return null;
        }

        return new ReadingStructure(Field(common, "NATURE"), Field(chronicle, "NOR"),
            Field(chronicle, "DATE_PUBLI"), Field(chronicle, "DATE_TEXTE"));
    }

    private static TextVersion? ReadVersion(XElement version, XElement? common, XElement? details, XElement? chronicle,
        string path, string id, DateOnly publishedAt, bool stock, bool readArticles)
    {
        var fullTitle = Field(details, "TITREFULL");
        var title = fullTitle ?? Field(details, "TITRE");
        var nature = Field(common, "NATURE");
        if (nature is null || title is null)
        {
            return null;
        }

        var nominal = nature is ("ARRETE" or "DECRET" or "DECISION") && title.Length <= 700 && !ExcludedScope().IsMatch(title);
        if (stock && !nominal)
        {
            return null;
        }

        var governmentAct = nominal ? ReadGovernmentAct(nature, title) : null;
        var additionalMeasure = nominal && ReadAdditionalMeasureKind(title) is not null;
        var metadataDate = Field(chronicle, "DATE_TEXTE");
        var signedAt = ReadActSignature(governmentAct, title, metadataDate, publishedAt, stock);
        var requiresSignature = governmentAct == GovernmentAct.PrimeMinisterAppointment || stock && governmentAct is not null;
        var cabinetTitle = nominal && nature == "ARRETE" && fullTitle is not null
            ? CabinetTitle().Match(CabinetLine(fullTitle)) : null;
        var primeMinisterCabinet = cabinetTitle?.Groups["composition"].Success == true;
        var validCabinetSignature = signedAt is { } cabinetSignedAt && cabinetSignedAt <= publishedAt &&
            (!primeMinisterCabinet || CabinetDate(cabinetTitle!, "signed") == cabinetSignedAt);
        var extractsFacts = nominal && (!requiresSignature || signedAt is not null) &&
            (!primeMinisterCabinet || validCabinetSignature) &&
            (governmentAct is not null || additionalMeasure || primeMinisterCabinet || ActTitle().IsMatch(title));
        if (stock && !extractsFacts)
        {
            return null;
        }

        var cabinet = extractsFacts && cabinetTitle is { Success: true } && validCabinetSignature &&
            details!.Elements("TITREFULL").Count() == 1 ? ReadStockCabinetEvidence(version, path, id) : null;
        var meta = common?.Parent;
        var readingEligible = readArticles && extractsFacts && signedAt is { } signature && signature <= publishedAt &&
            (stock || ReadActSignature(governmentAct, title, metadataDate, publishedAt, stock: true) == signature) &&
            HasUniqueFields(version, "META") && HasUniqueFields(meta, "META_COMMUN", "META_SPEC") &&
            HasUniqueFields(common, "ID", "ORIGINE", "URL", "NATURE") &&
            HasUniqueFields(meta?.Element("META_SPEC"), "META_TEXTE_CHRONICLE", "META_TEXTE_VERSION") &&
            HasUniqueFields(chronicle, "CID", "DATE_PUBLI", "DATE_TEXTE", "NOR") &&
            HasUniqueFields(details, "TITRE", "TITREFULL", "AUTORITE", "MINISTERE");
        return new TextVersion(title, nature, Field(chronicle, "NOR"), publishedAt, stock ? null : ParseDate(metadataDate),
            signedAt, Field(details, "AUTORITE"), Field(details, "MINISTERE"),
            governmentAct is not null, additionalMeasure, primeMinisterCabinet, cabinet, extractsFacts, readingEligible);
    }

    private static ArticleStatements? ReadArticle(XElement article, string id, string path, PublicationWindow window,
        bool stock, bool wantReading, out ArticleReading? reading)
    {
        reading = null;
        var context = article.Element("CONTEXTE")?.Element("TEXTE");
        var textId = Attribute(context, "cid");
        var nature = Attribute(context, "nature");
        var publishedAt = ParsePublication(Attribute(context, "date_publi"), window);
        var content = article.Element("BLOC_TEXTUEL")?.Element("CONTENU");
        if (textId is null || !TextId().IsMatch(textId) || nature is null || publishedAt is null || content is null)
        {
            return null;
        }

        var nominal = nature is "ARRETE" or "DECRET" or "DECISION";
        if (stock && !nominal)
        {
            return null;
        }

        var titles = context!.Elements("TITRE_TXT").Where(element => Attribute(element, "id_txt") == textId);
        var title = titles.FirstOrDefault()?.Value.Trim();
        var governmentAct = ReadGovernmentAct(nature, title);
        var metadataDate = Attribute(context, "date_signature");
        var signedAt = ReadActSignature(governmentAct, title, metadataDate, publishedAt.Value, stock, article: true);
        var requiresSignature = governmentAct == GovernmentAct.PrimeMinisterAppointment || stock && governmentAct is not null;
        var additionalMeasure = nominal ? ReadAdditionalMeasureKind(title) : null;
        var cabinetTitle = nature == "ARRETE" && title is { Length: <= 700 } && !titles.Skip(1).Any() &&
            article.Elements("CONTEXTE").Count() == 1 && context.Parent!.Elements("TEXTE").Count() == 1 &&
            article.Elements("BLOC_TEXTUEL").Count() == 1 && content.Parent!.Elements("CONTENU").Count() == 1
                ? CabinetTitle().Match(CabinetLine(title)) : null;

        var extractsFacts = nominal && (!requiresSignature || signedAt is not null);
        string[] excerpts = !stock || extractsFacts ? ArticleLines(content) : [];
        if (wantReading && nominal && title is { Length: > 0 and <= 700 } &&
            signedAt is { } signature && signature <= publishedAt.Value && excerpts.Length > 0 &&
            (stock || ReadActSignature(governmentAct, title, metadataDate, publishedAt.Value, stock: true, article: true) == signature) &&
            !titles.Skip(1).Any() && HasUniqueFields(article, "META", "CONTEXTE", "BLOC_TEXTUEL") &&
            HasUniqueFields(context.Parent, "TEXTE") && HasUniqueFields(content.Parent, "CONTENU") &&
            HasUniqueFields(article.Element("META"), "META_COMMUN") &&
            HasUniqueFields(article.Element("META")?.Element("META_COMMUN"), "ID", "ORIGINE", "URL"))
        {
            reading = new ArticleReading(textId, id, path, title, nature, Attribute(context, "nor"), publishedAt.Value,
                signature, excerpts);
        }

        List<JorfFact> facts = [];
        if (extractsFacts)
        {
            facts = governmentAct switch
            {
                GovernmentAct.Composition => ReadGovernmentFacts(id, path, excerpts, stock: true),
                GovernmentAct.PrimeMinisterAppointment => ReadPrimeMinisterAppointment(id, path, excerpts, stock: true),
                _ when additionalMeasure is not null => ReadAdditionalMeasureFacts(id, path, excerpts, additionalMeasure),
                _ when cabinetTitle?.Groups["composition"].Success == true => ReadStockPrimeMinisterCabinetFacts(id, path, excerpts),
                _ => ReadInstitutionalFacts(id, path, excerpts)
            };
        }

        return stock && facts.Count == 0
            ? null
            : new ArticleStatements(textId, nature, Attribute(context, "nor"), publishedAt.Value, stock ? null : ParseDate(metadataDate),
                signedAt, facts.DistinctBy(fact => fact.Id).ToArray(),
                governmentAct is null ? null : title, additionalMeasure is null ? null : title,
                cabinetTitle is { Success: true } ? title : null, stock ? null : excerpts);
    }

    private static List<JorfFact> ReadInstitutionalFacts(string id, string path, string[] excerpts)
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

            if (CollectiveCabinetHeading().IsMatch(excerpt) || CabinetCollectiveHeading().IsMatch(excerpt))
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
                var role = match.Groups["role"].Value;
                var cabinetMember = kind == "nomination" ? CabinetIndividualMember().Match(excerpt) : null;
                if (InstitutionalRole().IsMatch(role) || cabinetMember is { Success: true })
                {
                    facts.Add(CreateFact(id, path, index, kind, match.Groups["name"].Value, excerpt,
                        ReadEffectiveDate(excerpt), extractedRoleTitle:
                            StockRoleTitle(cabinetMember is { Success: true } ? cabinetMember.Groups["role"].Value : role)));
                }

                continue;
            }

            if (CabinetIndividualMember().Match(excerpt) is { Success: true } individual &&
                !OtherCabinetSubject().IsMatch(individual.Groups["role"].Value) && !CompoundDecision().IsMatch(excerpt))
            {
                cabinet = null;
                facts.Add(CreateFact(id, path, index, "nomination", individual.Groups["name"].Value, excerpt,
                    ReadEffectiveDate(excerpt), extractedRoleTitle: StockRoleTitle(individual.Groups["role"].Value)));
                continue;
            }

            if (cabinet is { } heading)
            {
                var member = CollectiveCabinetMember().Match(excerpt);
                if (member.Success && !OtherCabinetSubject().IsMatch(member.Groups["role"].Value) &&
                    !CompoundDecision().IsMatch(excerpt))
                {
                    facts.Add(CreateFact(id, path, index, "nomination", member.Groups["name"].Value, excerpt,
                        ReadCabinetEffectiveDate(excerpt, heading.EffectiveAt), heading.Locator, heading.Excerpt,
                        extractedRoleTitle: StockRoleTitle(member.Groups["role"].Value)));
                    continue;
                }

                cabinet = null;
            }
        }

        return facts;
    }

    private static JorfFact CreateFact(string id, string path, int index, string kind, string name, string excerpt,
        string? effectiveAt, string? contextLocator = null, string? contextExcerpt = null, string? governmentRole = null,
        string? extractedRoleTitle = null)
    {
        var statement = contextExcerpt is null ? excerpt : $"{contextExcerpt}\n{excerpt}";
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}\n{kind}\n{statement}")));
        return new JorfFact($"jorf:fact:{key}", kind, name, effectiveAt, id,
            ArticleLocator(path, id, index), excerpt, contextLocator, contextExcerpt, governmentRole, extractedRoleTitle);
    }

    internal static string ArticleLocator(string path, string id, int index, int? lastIndex = null) =>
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

    private static bool HasUniqueFields(XElement? element, params string[] names) =>
        element is null || names.All(name => !element.Elements(name).Skip(1).Any());

    private sealed record ReadingStructure(string? Nature, string? Nor, string? Publication, string? Signature)
    {
        public long RetainedBytes => 256 + 2L * ((Nature?.Length ?? 0) + (Nor?.Length ?? 0) +
            (Publication?.Length ?? 0) + (Signature?.Length ?? 0));

        public bool Matches(TextVersion version) =>
            (Nature is null || Nature == version.Nature) && (Nor is null || Nor == version.Nor) &&
            (Publication is null || ParseDate(Publication) == version.PublishedAt) &&
            (Signature is null or "2999-01-01" || ParseDate(Signature) == version.SignedAt);
    }

    private sealed record ArticleReading(string TextId, string ArticleId, string Path, string Title, string Nature,
        string? Nor, DateOnly PublishedAt, DateOnly SignedAt, string[] Segments)
    {
        public long RetainedBytes => 256 + 2L *
            (TextId.Length + ArticleId.Length + Path.Length + Title.Length + Nature.Length + (Nor?.Length ?? 0)) +
            Segments.Sum(segment => 24 + IntPtr.Size + 2L * segment.Length);

        public bool Matches(string textId, TextVersion version) =>
            TextId == textId && Nature == version.Nature && Nor == version.Nor &&
            PublishedAt == version.PublishedAt && SignedAt == version.SignedAt &&
            (CabinetLine(Title) == CabinetLine(version.Title) ||
                version.PrimeMinisterCabinet && CabinetTitlesMatch(Title, version.Title));
    }

    private sealed record TextVersion(
        string Title, string Nature, string? Nor, DateOnly PublishedAt, DateOnly? PublisherSignedAt, DateOnly? SignedAt,
        string? Authority, string? Ministry, bool GovernmentAppointment, bool AdditionalMeasure, bool PrimeMinisterCabinet,
        StockCabinetEvidence? Cabinet, bool ExtractsFacts, bool ReadingEligible)
    {
        public long RetainedBytes => 384 + 2L *
            (Title.Length + Nature.Length + (Nor?.Length ?? 0) + (Authority?.Length ?? 0) + (Ministry?.Length ?? 0)) +
            (Cabinet?.RetainedBytes ?? 0);
    }

    private sealed record ArticleStatements(
        string TextId, string Nature, string? Nor, DateOnly PublishedAt, DateOnly? PublisherSignedAt, DateOnly? SignedAt,
        IReadOnlyList<JorfFact> Facts, string? GovernmentTitle, string? AdditionalMeasureTitle, string? CabinetTitle, string[]? Segments)
    {
        public long RetainedBytes => 256 + 2L * (TextId.Length + Nature.Length + (Nor?.Length ?? 0) +
            (GovernmentTitle?.Length ?? 0) + (AdditionalMeasureTitle?.Length ?? 0) + (CabinetTitle?.Length ?? 0)) +
            Facts.Sum(fact => 336 + 2L * (fact.Id.Length + fact.Kind.Length + fact.PersonName.Length +
                (fact.EffectiveAt?.Length ?? 0) + fact.ArticleId.Length + fact.Locator.Length + fact.Excerpt.Length +
                (fact.ContextLocator?.Length ?? 0) + (fact.ContextExcerpt?.Length ?? 0) + (fact.GovernmentRole?.Length ?? 0) +
                (fact.ExtractedRoleTitle?.Length ?? 0)));
    }

    private sealed record ParsedArchive(
        IReadOnlyList<JorfAct> Acts, int Texts, int Articles, IReadOnlyList<JorfArticleScope>? ReplacedArticles,
        IReadOnlyList<JorfTextScope>? ReplacedTexts, IReadOnlyList<JorfRemovedNominalObject>? RemovedNominalObjects,
        IReadOnlyList<JorfAttributionProof>? AttributionProofs = null);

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

    [GeneratedRegex(@"\A" + NamePattern + @", (?:en qualité de )?(?<role>(?:directeur|directrice|conseiller|conseillère|chef|cheffe|secrétaire|chargé de mission|chargée de mission|responsable|attaché|attachée|porte-parole)\b[^;.!?]*?)[.;]?\z",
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
