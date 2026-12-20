using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record FranceInvestCatalogueArticle(DateOnly PublishedOn, string Title, Uri CatalogueUrl, Uri ArticleUrl,
    DateTimeOffset CapturedAt, IReadOnlyList<Uri> PdfUrls);
internal sealed record FranceInvestStudy(SourceDocument Document, FranceInvestPage[] Pages, Uri ArticleUrl);
internal sealed record FranceInvestPage(int Number, string Text);

internal sealed partial class FranceInvestStudiesConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "france-invest-studies";
    public const string Publisher = "France Invest";
    public const string License = "© France Invest, droits de reproduction réservés";
    private const string CatalogueUrl = "https://www.franceinvest.eu/category/etudes/";
    private const int MaxCataloguePages = 48;
    private const int MaxCatalogueBytes = 2 * 1024 * 1024;
    private const int MaxPdfBytes = 24 * 1024 * 1024;
    private const int MaxAttachmentLeadMonths = 6;
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    public async Task<IReadOnlyList<FranceInvestCatalogueArticle>> ReadCatalogueAsync(DateOnly from, DateOnly through,
        CancellationToken token)
    {
        if (from > through)
            throw new ArgumentOutOfRangeException(nameof(from));

        using var client = clients.CreateClient(Source);
        var entries = new Dictionary<Uri, FranceInvestCatalogueArticle>();
        var current = new Uri(CatalogueUrl);
        DateOnly? previous = null;
        for (var number = 1; number <= MaxCataloguePages; number++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var capturedAt = clock.GetUtcNow();
            using var response = await ReadResponseAsync(client, current, "text/html", MaxCatalogueBytes, timeout.Token);
            var html = await response.Content.ReadAsStringAsync(timeout.Token);
            Telemetry.DownloadBytes.Add(response.Content.Headers.ContentLength ?? 0, SourceTag);
            using var page = new HtmlParser().ParseDocument(html);
            var posts = page.QuerySelectorAll("main.js-post[data-idpost]");
            var articles = ReadArticles(page, current);
            if (posts.Length == 0 || posts.Length != articles.Length)
                throw new InvalidDataException("Le catalogue France Invest ne permet pas de relier ses études à leurs articles.");

            for (var index = 0; index < posts.Length; index++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var heading = posts[index];
                var body = heading.NextElementSibling;
                var post = heading.GetAttribute("data-idpost");
                var title = Normalize(heading.QuerySelector("h1.title")?.TextContent ?? "");
                if (string.IsNullOrEmpty(post) || string.IsNullOrEmpty(title) || title.Contains('@') ||
                    body?.GetAttribute("data-post") != post || !body.ClassList.Contains("main-inner"))
                {
                    throw new InvalidDataException("Une étude du catalogue France Invest est dépourvue d’un contenu identifiable.");
                }

                var published = await ReadDateAsync(client, articles[index], heading, post, title, timeout.Token);
                if (previous is { } newer && published > newer)
                    throw new InvalidDataException("Les dates de publication du catalogue France Invest ne sont plus décroissantes.");
                previous = published;
                if (published < from || published > through)
                    continue;

                // The download buttons and file blocks describe attachments to this publication.
                // Text links in the archive and methodology sections often point to older editions.
                var pdfs = new HashSet<Uri>();
                foreach (var link in body.QuerySelectorAll("a.wp-block-button__link[href], .wp-block-file a[href]"))
                {
                    if (Uri.TryCreate(current, link.GetAttribute("href"), out var pdf) && IsOfficialPdf(pdf) &&
                        !PredatesStudy(pdf, published))
                        pdfs.Add(pdf);
                }

                var article = new FranceInvestCatalogueArticle(published, title, current, articles[index], capturedAt,
                    pdfs.OrderBy(pdf => pdf.AbsoluteUri, StringComparer.Ordinal).ToArray());
                if (!entries.TryAdd(article.ArticleUrl, article))
                    throw new InvalidDataException("Une étude figure plusieurs fois dans la pagination du catalogue France Invest.");
            }

            if (previous < from || page.QuerySelector("head link[rel~=next]") is not { } linkToNext)
                return entries.Values.ToArray();

            var next = new Uri(CatalogueUrl + $"page/{number + 1}/");
            if (!Uri.TryCreate(current, linkToNext.GetAttribute("href"), out var target) || target != next)
                throw new InvalidDataException("La pagination du catalogue France Invest ne désigne pas la page officielle suivante.");
            current = next;
        }

        throw new InvalidDataException("La période excède la limite de pagination du catalogue France Invest.");
    }

    public async Task<FranceInvestStudy> ReadStudyAsync(FranceInvestCatalogueArticle article, Uri pdf, CancellationToken token)
    {
        if (!IsOfficialPdf(pdf) || !article.PdfUrls.Contains(pdf) ||
            !IsOfficial(article.ArticleUrl) || !ArticlePath().IsMatch(article.ArticleUrl.AbsolutePath) ||
            !IsOfficial(article.CatalogueUrl) || !CataloguePath().IsMatch(article.CatalogueUrl.AbsolutePath))
            throw new InvalidDataException("L’étude ne désigne pas une publication officielle de France Invest.");

        var collectedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var client = clients.CreateClient(Source);
        using var response = await ReadResponseAsync(client, pdf, "application/pdf", MaxPdfBytes, timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        Telemetry.DownloadBytes.Add(payload.Length, SourceTag);
        var pages = ReadPages(payload, timeout.Token);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var attachment = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{article.ArticleUrl.AbsoluteUri}\n{pdf.AbsoluteUri}")));
        var filename = Uri.UnescapeDataString(pdf.Segments[^1]);
        var document = new SourceDocument($"{Source}:{attachment}:{hash}", Publisher, "Études", pdf.AbsolutePath,
            pdf.AbsoluteUri, article.Title, collectedAt.ToString("O"), article.PublishedOn.ToString("yyyy-MM-dd", French),
            filename, License, hash);
        return new FranceInvestStudy(document, pages, article.ArticleUrl);
    }

    private static FranceInvestPage[] ReadPages(byte[] payload, CancellationToken token)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(payload, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = false });
        if (pdf.NumberOfPages is < 1 or > 180)
            throw new InvalidDataException("Pagination France Invest hors limite.");
        var pages = new List<FranceInvestPage>();
        for (var number = 1; number <= pdf.NumberOfPages; number++)
        {
            token.ThrowIfCancellationRequested();
            var page = pdf.GetPage(number);
            if (page.Letters.Count > 50_000)
                throw new InvalidDataException("Page PDF France Invest hors limite.");
            if (page.Rotation.Value != 0)
                throw new InvalidDataException("Page PDF France Invest tournée, lecture incomplète.");
            var content = UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page, true);
            if (!string.IsNullOrWhiteSpace(content))
                pages.Add(new(number, content));
        }
        if (pages.Count == 0)
            throw new InvalidDataException("Aucune page PDF exploitable.");
        return [.. pages];
    }

    private static async Task<DateOnly> ReadDateAsync(HttpClient client, Uri article, IElement heading, string post,
        string title, CancellationToken token)
    {
        var date = Normalize(heading.QuerySelector("p.date")?.TextContent ?? "");
        if (date.StartsWith("1er ", StringComparison.Ordinal))
            date = "1 " + date[4..];
        if (DateOnly.TryParseExact(date, ["d MMMM yyyy", "dd MMMM yyyy"], French, DateTimeStyles.None, out var published))
            return published;

        // Some studies omit the displayed date even though the same official article declares it in publication metadata.
        using var response = await ReadResponseAsync(client, article, "text/html", MaxCatalogueBytes, token);
        var html = await response.Content.ReadAsStringAsync(token);
        Telemetry.DownloadBytes.Add(response.Content.Headers.ContentLength ?? 0, SourceTag);
        using var page = new HtmlParser().ParseDocument(html);
        var canonical = page.QuerySelector("head link[rel~=canonical]")?.GetAttribute("href");
        var articleHeading = page.QuerySelector("main.js-post[data-idpost]");
        var timestamps = page.QuerySelectorAll("head meta[property='article:published_time']");
        var stamp = timestamps.Length == 1 ? timestamps[0].GetAttribute("content") : null;
        if (!Uri.TryCreate(article, canonical, out var reference) || reference != article ||
            articleHeading?.GetAttribute("data-idpost") != post ||
            Normalize(articleHeading.QuerySelector("h1.title")?.TextContent ?? "") != title ||
            !DateTime.TryParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            throw new InvalidDataException("Une étude du catalogue France Invest est dépourvue d’une date de publication explicite.");
        }

        return DateOnly.ParseExact(stamp.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static Uri[] ReadArticles(IDocument page, Uri catalogue)
    {
        foreach (var script in page.QuerySelectorAll("head script[type='application/ld+json']"))
        {
            using var metadata = JsonDocument.Parse(script.TextContent);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object ||
                !metadata.RootElement.TryGetProperty("@graph", out var graph) || graph.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var entity in graph.EnumerateArray())
            {
                if (entity.ValueKind != JsonValueKind.Object || !entity.TryGetProperty("mainEntity", out var main) ||
                    main.ValueKind != JsonValueKind.Object ||
                    !main.TryGetProperty("itemListElement", out var items) || items.ValueKind != JsonValueKind.Array)
                    continue;

                var articles = new List<Uri>();
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("position", out var position) ||
                        !int.TryParse(position.ToString(), CultureInfo.InvariantCulture, out var ordinal) ||
                        ordinal != articles.Count + 1 || !item.TryGetProperty("url", out var url) ||
                        url.ValueKind != JsonValueKind.String || !Uri.TryCreate(catalogue, url.GetString(), out var article) ||
                        !IsOfficial(article) || !ArticlePath().IsMatch(article.AbsolutePath))
                    {
                        throw new InvalidDataException("Un article du catalogue France Invest a une référence invalide.");
                    }
                    articles.Add(article);
                }
                return articles.Distinct().ToArray();
            }
        }
        return [];
    }

    private static async Task<HttpResponseMessage> ReadResponseAsync(HttpClient client, Uri url, string mediaType,
        int maxBytes, CancellationToken token)
    {
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        try
        {
            PublicationRateLimitedException.ThrowIfLimited(response);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
                response.Content.Headers.ContentType?.MediaType != mediaType)
            {
                throw new InvalidDataException("La publication France Invest n’a pas été renvoyée directement au format attendu.");
            }

            await response.Content.LoadIntoBufferAsync(maxBytes, token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsOfficial(Uri url) => url is
    {
        IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, Host: "www.franceinvest.eu", UserInfo.Length: 0,
        Query.Length: 0, Fragment.Length: 0
    } &&
        !url.AbsolutePath.Contains("%2f", StringComparison.OrdinalIgnoreCase) &&
        !url.AbsolutePath.Contains("%5c", StringComparison.OrdinalIgnoreCase) &&
        !Uri.UnescapeDataString(url.AbsolutePath).Any(c => c == '@' || char.IsControl(c));

    private static bool IsOfficialPdf(Uri url) => IsOfficial(url) &&
        url.AbsolutePath.StartsWith("/wp-content/uploads/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    private static bool PredatesStudy(Uri pdf, DateOnly published)
    {
        // A republished post can keep a download button for a much earlier edition.
        // A dated uploads folder can disqualify that link, while the article supplies the publication date.
        var folder = UploadMonth().Match(pdf.AbsolutePath);
        if (!folder.Success)
            return false;

        var year = int.Parse(folder.Groups["year"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(folder.Groups["month"].Value, CultureInfo.InvariantCulture);
        return (published.Year - year) * 12 + published.Month - month > MaxAttachmentLeadMonths;
    }

    private static string Normalize(string value) => Whitespace().Replace(value, " ").Trim();

    [GeneratedRegex(@"\A/(?:[A-Za-z0-9-]|%[A-Fa-f0-9]{2})+/\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArticlePath();

    [GeneratedRegex(@"\A/category/etudes/(?:page/[1-9][0-9]*/)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CataloguePath();

    [GeneratedRegex(@"\A/wp-content/uploads/(?<year>[12][0-9]{3})/(?<month>0[1-9]|1[0-2])/", RegexOptions.CultureInvariant)]
    private static partial Regex UploadMonth();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
