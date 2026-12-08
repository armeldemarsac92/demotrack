using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record GroupeSosCatalogueEntry(DateOnly PublishedOn, string Title, Uri ArticleUrl, string Teaser = "");
internal sealed record GroupeSosNewsArticle(SourceDocument Document, IReadOnlyList<GroupeSosNewsRole> Roles);
internal sealed record GroupeSosNewsRole(string Name, string Title, string Organization, string Locator);

internal sealed partial class GroupeSosNewsConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "groupe-sos-news";
    public const string Publisher = "Groupe SOS";
    private const int MaxCatalogueBytes = 4 * 1024 * 1024;
    private const int MaxArticleBytes = 1024 * 1024;
    private const int MaxEntries = 4_000;
    private const int MaxParagraphs = 300;
    private const int MaxParagraphLength = 4_000;
    private static readonly Uri CatalogueUrl = new("https://www.groupe-sos.org/actus/");
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    private const string NamePart = @"\p{Lu}[\p{L}\p{M}]*(?:[’'\-]\p{L}[\p{L}\p{M}]*)*";
    private const string Person = @"(?<name>" + NamePart + @"(?: (?:de |du |des |da |van |von |d[’'])?" + NamePart + @"){1,5})";
    private const string Role = @"(?<role>(?i:(?:(?:co[- ]|vice[- ])?(?:président(?:e)?|direct(?:eur|rice)|fondateu(?:r|se)|délégué(?:e)?)|responsable|administrat(?:eur|rice)|secrétaire|chargé(?:e)?)(?: général(?:e)?| juridique| financi(?:er|ère)| exécut(?:if|ive)| régional(?:e)?| national(?:e)?| territorial(?:e)?| adjoint(?:e)?| scientifique)?(?: des affaires publiques| des relations institutionnelles| de la communication)?))";
    private const string OrganizationPart = @"[\p{Lu}\p{N}][\p{L}\p{M}\p{N}’'&.\-]*";
    private const string Organization = @"(?<organization>" + OrganizationPart +
        @"(?: (?:de |du |des |la |le |de la |de l[’'])?" + OrganizationPart + @"){0,8})";
    private const string Attribution = Person + @", " + Role + @" (?:chez |du |des |de la |de l[’']|de |d[’'])" +
        Organization;

    public Task<IReadOnlyList<GroupeSosCatalogueEntry>> ReadCatalogueAsync(DateOnly from, DateOnly through,
        CancellationToken token) => ReadCatalogueAsync(from, through, includeTeasers: false, token);

    public Task<IReadOnlyList<GroupeSosCatalogueEntry>> ReadAffiliationCatalogueAsync(DateOnly from, DateOnly through,
        CancellationToken token) => ReadCatalogueAsync(from, through, includeTeasers: true, token);

    private async Task<IReadOnlyList<GroupeSosCatalogueEntry>> ReadCatalogueAsync(DateOnly from, DateOnly through,
        bool includeTeasers, CancellationToken token)
    {
        if (from > through)
            throw new ArgumentOutOfRangeException(nameof(from));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Source);
        using var response = await ReadPageAsync(client, CatalogueUrl, MaxCatalogueBytes, timeout.Token);
        using var page = await ParseCompletePageAsync(response, timeout.Token);
        ValidateCanonical(page, CatalogueUrl);
        var grid = Unique(page, ".block_categorygrid [id^=grid_].flexible_section_content");
        var items = grid.QuerySelectorAll(":scope > .item");
        const string gridPrefix = "grid_";
        var gridId = grid.Id ?? "";
        if (items.Length is 0 or > MaxEntries || gridId.Length <= gridPrefix.Length ||
            grid.NextElementSibling is not { } pagination ||
            !pagination.ClassList.Contains("paginationholder") ||
            !pagination.ClassList.Contains("paginationholder_" + gridId[gridPrefix.Length..]) ||
            pagination.ChildElementCount != 0 ||
            page.QuerySelector("head link[rel~=next]") is not null ||
            page.QuerySelectorAll(".item_actus_content_outer").Length != items.Length)
            throw new InvalidDataException("Le catalogue Groupe SOS ne correspond plus à la liste publique attendue.");

        var entries = new List<GroupeSosCatalogueEntry>();
        var urls = new HashSet<Uri>();
        for (var index = 0; index < items.Length; index++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var item = items[index];
            if (!item.ClassList.Contains("elem-" + (index + 1).ToString(CultureInfo.InvariantCulture)))
                throw new InvalidDataException("Le catalogue Groupe SOS contient une séquence de cartes incomplète.");

            var card = Unique(item, ".item_actus_content_outer");
            var date = ReadDate(Unique(card, "p.small").TextContent);
            var title = Normalize(Unique(card, "h3").TextContent);
            var teaser = includeTeasers ? Normalize(Unique(card, ":scope > div.item_actus_content").TextContent) : "";
            var link = Unique(card, "a.readmorebutton[href]").GetAttribute("href");
            if (string.IsNullOrEmpty(title) || !Uri.TryCreate(CatalogueUrl, link, out var url) ||
                !IsArticleUrl(url) || !urls.Add(url))
                throw new InvalidDataException("Le catalogue Groupe SOS contient une référence d’actualité invalide ou dupliquée.");

            if (date >= from && date <= through)
                entries.Add(new GroupeSosCatalogueEntry(date, title, url, teaser));
        }

        return entries;
    }

    public async Task<GroupeSosNewsArticle> ReadArticleAsync(GroupeSosCatalogueEntry entry, CancellationToken token)
    {
        if (!IsArticleUrl(entry.ArticleUrl))
            throw new InvalidDataException("La référence ne désigne pas une actualité officielle du Groupe SOS.");

        var capturedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Source);
        using var response = await ReadPageAsync(client, entry.ArticleUrl, MaxArticleBytes, timeout.Token);
        using var page = await ParseCompletePageAsync(response, timeout.Token);
        ValidateCanonical(page, entry.ArticleUrl);
        var article = Unique(page, "#single_post");
        var template = Unique(article, ":scope > .block_innertemplate");
        var heading = Unique(template, "#actus_tetiere h1");
        var dateline = Unique(template, "#actusdetail h4.actus_liste_elem_cont_date");
        var datelineParts = dateline.TextContent.Split('•');
        if (Normalize(heading.TextContent) != entry.Title || datelineParts.Length != 2 ||
            ReadDate(datelineParts[0]) != entry.PublishedOn)
            throw new InvalidDataException("L’actualité Groupe SOS ne correspond pas au titre et à la date du catalogue.");

        var body = Unique(template, "#actusdetail .actualites_content");
        if (string.IsNullOrWhiteSpace(body.TextContent))
            throw new InvalidDataException("Le corps de l’actualité Groupe SOS est vide.");

        var sections = article.QuerySelectorAll(":scope > .flexible_section:not(.block_innertemplate, .block_categorygrid)");
        var roles = ReadRoles(body, sections, timeout.Token);
        var publishedAt = entry.PublishedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Hash the validated editorial HTML, including the marked quote credits, without the changing site shell.
        var editorial = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entry.Title,
            PublishedAt = publishedAt,
            Body = body.InnerHtml,
            Sections = sections.Select(section => section.InnerHtml)
        });
        var hash = Convert.ToHexStringLower(SHA256.HashData(editorial));
        var articlePath = entry.ArticleUrl.AbsolutePath;
        var document = new SourceDocument($"{Source}:{articlePath}:{hash}", Publisher, "Actualités", articlePath,
            entry.ArticleUrl.AbsoluteUri, entry.Title, capturedAt.ToString("O", CultureInfo.InvariantCulture),
            publishedAt, articlePath,
            "© Groupe SOS, droits de reproduction réservés", hash);
        return new GroupeSosNewsArticle(document, roles);
    }

    private static IReadOnlyList<GroupeSosNewsRole> ReadRoles(IElement body, IEnumerable<IElement> sections,
        CancellationToken token)
    {
        var paragraphs = body.QuerySelectorAll("p");
        var credits = sections.SelectMany(section => section.QuerySelectorAll(".colonne_inner.bordertoprouge > p")).ToArray();
        if (paragraphs.Length + credits.Length > MaxParagraphs ||
            paragraphs.Concat(credits).Any(paragraph => paragraph.TextContent.Length > MaxParagraphLength))
            throw new InvalidDataException("L’actualité Groupe SOS dépasse la limite de paragraphes analysables.");

        var roles = new List<GroupeSosNewsRole>();
        for (var index = 0; index < paragraphs.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var paragraph = Normalize(paragraphs[index].TextContent);
            var quoteStart = paragraph.IndexOf('«');
            var quoteEnd = paragraph.LastIndexOf('»');
            if (quoteStart < 0 || quoteEnd <= quoteStart + 1)
                continue;

            var locator = $"Corps de l’actualité, paragraphe {index + 1}";
            if (quoteEnd == paragraph.Length - 1 && quoteStart > 0)
                AddRole(QuoteIntroduction().Match(paragraph[..quoteStart].Trim()), locator, roles);
            if (quoteStart == 0 && quoteEnd < paragraph.Length - 1)
                AddRole(QuoteConclusion().Match(paragraph[(quoteEnd + 1)..].Trim()), locator, roles);
        }

        for (var index = 0; index < credits.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var paragraph = credits[index];
            var name = paragraph.FirstElementChild;
            var caption = Normalize(paragraph.TextContent);
            if (name?.LocalName != "strong" || caption.Length > 220 ||
                !caption.StartsWith(Normalize(name.TextContent) + ", ", StringComparison.Ordinal) ||
                paragraph.PreviousElementSibling is not { LocalName: "p" } quote ||
                Normalize(quote.TextContent) is not ['«', .., '»'])
                continue;

            var match = QuoteCredit().Match(caption);
            if (match.Success && match.Groups["name"].Value == Normalize(name.TextContent))
                AddRole(match, $"Blocs de citation, paragraphe {index + 1}", roles);
        }

        return roles;
    }

    private static async Task<IDocument> ParseCompletePageAsync(HttpResponseMessage response, CancellationToken token)
    {
        var html = await response.Content.ReadAsStringAsync(token);
        // The HTML parser itself repairs prematurely closed documents and cannot distinguish a truncated response.
        if (!ClosingPage().IsMatch(html))
            throw new InvalidDataException("La réponse HTML du Groupe SOS est tronquée.");

        var page = new HtmlParser().ParseDocument(html);
        var footer = page.QuerySelector("footer#footer");
        if (footer is not null && footer.Closest("#single_post, .block_categorygrid") is null)
            return page;

        page.Dispose();
        throw new InvalidDataException("La réponse HTML du Groupe SOS ne contient pas la fin de page attendue.");
    }

    private static void AddRole(Match match, string locator, List<GroupeSosNewsRole> roles)
    {
        if (!match.Success)
            return;

        var name = match.Groups["name"].Value;
        var title = match.Groups["role"].Value;
        var organization = match.Groups["organization"].Value.TrimEnd('.');
        var qualifier = match.Groups["qualifier"].Value;
        if (name.Length <= 100 && title.Length + qualifier.Length <= 110 && organization.Length <= 100)
            roles.Add(new GroupeSosNewsRole(name, title + qualifier, organization, locator));
    }

    private static async Task<HttpResponseMessage> ReadPageAsync(HttpClient client, Uri url, int maxBytes,
        CancellationToken token)
    {
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        try
        {
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != url.AbsoluteUri ||
                response.Content.Headers.ContentType?.MediaType != "text/html")
                throw new InvalidDataException("Le Groupe SOS n’a pas renvoyé la page HTML officielle demandée.");

            await response.Content.LoadIntoBufferAsync(maxBytes, token);
            Telemetry.DownloadBytes.Add(response.Content.Headers.ContentLength ?? 0, SourceTag);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static void ValidateCanonical(IDocument page, Uri expected)
    {
        var canonical = Unique(page, "head link[rel~=canonical]").GetAttribute("href");
        if (string.IsNullOrWhiteSpace(canonical) || !Uri.TryCreate(expected, canonical, out var actual) ||
            actual.AbsoluteUri != expected.AbsoluteUri)
            throw new InvalidDataException("La référence canonique de la page Groupe SOS a changé.");
    }

    private static IElement Unique(IParentNode parent, string selector)
    {
        var elements = parent.QuerySelectorAll(selector);
        return elements.Length == 1
            ? elements[0]
            : throw new InvalidDataException($"Le balisage Groupe SOS ne contient pas l’élément attendu {selector}.");
    }

    private static bool IsArticleUrl(Uri url) => url is
        { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, Host: "www.groupe-sos.org", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 } &&
        ArticlePath().IsMatch(Uri.UnescapeDataString(url.AbsolutePath));

    private static DateOnly ReadDate(string raw)
    {
        var value = Normalize(raw);
        if (value.StartsWith("1er ", StringComparison.Ordinal))
            value = "1 " + value[4..];
        return DateOnly.TryParseExact(value, ["d MMMM yyyy", "dd MMMM yyyy"], French, DateTimeStyles.None, out var date)
            ? date
            : throw new InvalidDataException("Le Groupe SOS n’indique pas de date de publication française exploitable.");
    }

    private static string Normalize(string value) => Whitespace().Replace(value, " ").Trim();

    [GeneratedRegex(@"\A/actualites/[\p{L}\p{M}0-9·∙-]+/\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArticlePath();

    [GeneratedRegex(@"\A[Pp]our " + Attribution + @" :\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex QuoteIntroduction();

    [GeneratedRegex(@"\A(?:précise|déclare|ajoute|explique|souligne|indique) " + Attribution + @"[.]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex QuoteConclusion();

    [GeneratedRegex(@"\A" + Attribution + @"(?<qualifier>, chargé(?:e)? (?:de |des |du |d[’'])[\p{Ll}\p{M}’'\-]+(?: [\p{Ll}\p{M}’'\-]+){0,12})?[.]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex QuoteCredit();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"</body>\s*</html>\s*(?:<!--(?:(?!-->)[\s\S])*-->\s*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ClosingPage();
}
