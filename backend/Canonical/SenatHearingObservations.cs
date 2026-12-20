using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "senat-hearings";
    private const string MappingVersion = "rules:5";
    private const string AppendixMappingVersion = "rules:6";
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const string OfficialSite = "https://www.senat.fr";
    private const string License = "Conditions de reproduction du Sénat (https://www.senat.fr/mentions-legales.html)";
    private static readonly Uri Origin = new(OfficialSite);
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public static bool IsSupportedSelector(string selector) => AppendixPath().IsMatch(selector);

    public async Task<SenateHearingEdition> ReadManualReportAsync(string selector, CancellationToken token)
    {
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        using var appendix = await ReadSelectedAppendixAsync(client, selector, timeout.Token);
        return ReadAppendixEdition(appendix, timeout.Token);
    }

    private async Task<VerifiedAppendix> ReadSelectedAppendixAsync(HttpClient client, string selector,
        CancellationToken token, string? archiveSession = null)
    {
        var path = AppendixPath().Match(selector);
        if (!path.Success)
            throw new ArgumentException("Indiquez le chemin de la page HTML numérotée d’une annexe du Sénat.", nameof(selector));

        var report = path.Groups["report"].Value;
        var appendixUrl = new Uri(Origin, selector);
        var reportUrl = new Uri(Origin, $"/rap/{report}/{report}.html");
        var coverBytes = await DownloadAsync(client, reportUrl, token);
        using var cover = await ParseAsync(coverBytes, token);
        var edition = ReadEdition(cover, reportUrl, path, archiveSession);

        var links = cover.QuerySelectorAll(".page-content section.section li > a[href]")
            .Select(link => (Title: Text(link), Href: link.GetAttribute("href")))
            .Where(link => AppendixHeading().IsMatch(link.Title)).Distinct().ToArray();
        if (links is not [var link] || !Uri.TryCreate(reportUrl, link.Href, out var linked) ||
            linked.GetLeftPart(UriPartial.Query) != appendixUrl.AbsoluteUri || !AppendixAnchor().IsMatch(linked.Fragment))
        {
            throw new InvalidDataException("Le sommaire du Sénat ne désigne pas cette page comme annexe d’auditions unique.");
        }

        return await ReadVerifiedAppendixAsync(client, reportUrl, linked, link.Title, edition, path, token,
            archiveSession);
    }

    private async Task<VerifiedAppendix> ReadVerifiedAppendixAsync(HttpClient client, Uri reportUrl, Uri linked,
        string title, SenateReportEdition edition, Match path, CancellationToken token, string? archiveSession = null)
    {
        var appendixUrl = new Uri(linked.GetLeftPart(UriPartial.Path));
        var appendixBytes = await DownloadAsync(client, appendixUrl, token);
        var appendix = await ParseAsync(appendixBytes, token);
        try
        {
            var appendixEdition = ReadEdition(appendix, reportUrl, path, archiveSession);
            if ((appendixEdition.Title, appendixEdition.Date) != (edition.Title, edition.Date))
                throw new InvalidDataException("Le titre ou la date de l’annexe diffère du sommaire du Sénat.");

            var heading = appendix.GetElementById(linked.Fragment[1..])?.Closest("h2");
            if (heading?.ParentElement is not { LocalName: "section" } section || !section.ClassList.Contains("section") ||
                !AppendixHeading().IsMatch(Text(heading)) || Text(heading) != title)
            {
                throw new InvalidDataException("Le titre d’annexe ne correspond pas au renvoi du sommaire du Sénat.");
            }

            var scope = $"{path.Groups["report"].Value}:hearings";
            var document = SenateDocument(scope, (edition.Title, edition.Date), $"{edition.Title} — {title}", appendixUrl,
                appendixBytes, AppendixMappingVersion);
            return new VerifiedAppendix(appendix, heading, document, reportUrl, linked, edition.Date, appendixBytes);
        }
        catch
        {
            appendix.Dispose();
            throw;
        }
    }

    private static SenateHearingEdition ReadAppendixEdition(VerifiedAppendix appendix, CancellationToken token)
    {
        var passages = ReadAppendixPassages(appendix.Heading, appendix.Anchor.Fragment[1..], token);
        var empty = ExplicitlyEmptyAppendix(appendix.Heading);
        if (passages.Length == 0 && !empty)
            return new(appendix.Document.ExternalId, null);
        var asset = new HearingAsset(appendix.Document, appendix.DepositedOn, appendix.Cover.AbsoluteUri,
            empty ? [] : passages, appendix.OriginalDocument);
        return new(appendix.Document.ExternalId, asset);
    }

    private static HearingPassage[] ReadAppendixPassages(IElement heading, string anchor, CancellationToken token)
    {
        List<HearingPassage> passages = [];
        var ordinal = 0;
        var dateContextInterrupted = false;
        foreach (var (block, text) in HearingSectionBlocks(heading, token))
        {
            if (block.LocalName is not ("p" or "li" or "ul" or "ol"))
            {
                dateContextInterrupted = true;
                continue;
            }
            ordinal++;
            if (text.Length == 0)
            {
                dateContextInterrupted = true;
                continue;
            }

            var emphasized = block.QuerySelector("strong, b");
            passages.Add(new HearingPassage($"{anchor}@p{ordinal}", text,
                DateContextInterrupted: dateContextInterrupted || emphasized is not null && Text(emphasized) == text ||
                    block.QuerySelector("br, li, p, ul, ol, table") is not null));
            dateContextInterrupted = false;
        }
        return passages.ToArray();
    }

    internal static HearingPassage[] ProofPassages(string scope, string url, string cover, DateOnly deposit, byte[] contents)
    {
        if (!TryReadOfficialLink(Origin, cover, out var coverUrl) || !TryReadOfficialLink(Origin, url, out var appendix) ||
            coverUrl.Fragment != "" || appendix.Fragment != "" || CoverPath().Match(coverUrl.AbsolutePath) is not { Success: true } path ||
            scope != path.Groups["report"].Value + ":hearings")
            return [];
        if (appendix.AbsolutePath.EndsWith(".pdf", StringComparison.Ordinal))
            return ReadPdfProof(coverUrl, appendix, path, deposit, contents);
        if (AppendixPath().Match(appendix.AbsolutePath).Groups["report"].Value != path.Groups["report"].Value ||
            !HearingAnnexProof.CompleteHtml(contents))
            return [];
        using var stream = new MemoryStream(contents);
        using var html = new HtmlParser().ParseDocument(stream);
        if (ReadEdition(html, coverUrl, path).Date != deposit)
            return [];
        var headings = html.QuerySelectorAll("section.section h2").Where(heading => AppendixHeading().IsMatch(Text(heading))).ToArray();
        if (headings is not [var title])
            return [];
        var anchors = title.QuerySelectorAll("[id]").Select(item => item.Id).Append(title.Id)
            .Where(id => id is { Length: > 0 } && AppendixAnchor().IsMatch("#" + id)).Distinct().ToArray();
        if (anchors is not [{ Length: > 0 } anchor] || html.QuerySelectorAll("[id]").Count(item => item.Id == anchor) != 1)
            return [];
        return ReadAppendixPassages(title, anchor, CancellationToken.None);
    }

    private ObservationDocument SenateDocument(string scope, (string Title, DateOnly Date) edition,
        string title, Uri url, byte[] bytes, string mappingVersion = MappingVersion)
    {
        var depositedOn = edition.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new ObservationDocument(scope, $"{mappingVersion}:{depositedOn}", "Sénat", title,
            url.AbsoluteUri, License, clock.GetUtcNow(), PublishedOn: null, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static bool ExplicitlyEmptyAppendix(IElement heading)
    {
        return heading.NextElementSibling is { LocalName: "p" } paragraph &&
            paragraph.QuerySelector("a[href], br") is null && EmptyAppendixLabel().IsMatch(Text(paragraph)) &&
            paragraph.NextElementSibling?.LocalName is null or "nav" or "h2";
    }

    private static CancellationTokenSource ReadTimeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        return timeout;
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != url || response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Le Sénat n’a pas renvoyé un document HTML complet à l’URL officielle.");
        }

        await response.Content.LoadIntoBufferAsync(MaxPageBytes, token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private static async Task<IDocument> ParseAsync(byte[] bytes, CancellationToken token)
    {
        var ending = Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - 256)));
        if (!HtmlEnding().IsMatch(ending))
            throw new InvalidDataException("Le document HTML du Sénat est incomplet.");

        using var stream = new MemoryStream(bytes);
        return await new HtmlParser().ParseDocumentAsync(stream, token);
    }

    private static SenateReportEdition ReadEdition(IDocument html, Uri reportUrl, Match path,
        string? archiveSession = null)
    {
        var canonical = html.QuerySelectorAll("head link[rel='canonical']");
        var titles = html.QuerySelectorAll("header h1.page-title");
        if (canonical.Length != 1 || canonical[0].GetAttribute("href") != reportUrl.AbsoluteUri ||
            titles.Length != 1 || titles[0].ParentElement is not { } metadata || Text(titles[0]).Length is 0 or > 500)
        {
            throw new InvalidDataException("L’édition officielle du rapport du Sénat est introuvable.");
        }

        var dates = metadata.QuerySelectorAll("p > time[date]");
        if (dates.Length != 1 || dates[0].ParentElement is not { } notice ||
            DepositNotice().Match(Text(notice)) is not { Success: true } deposit ||
            deposit.Groups["number"].Value.TrimStart('0') != path.Groups["number"].Value.TrimStart('0') ||
            (archiveSession is null
                ? !deposit.Groups["year"].Value.EndsWith(path.Groups["year"].Value, StringComparison.Ordinal)
                : deposit.Groups["session"].Value != archiveSession) ||
            Text(dates[0]) != deposit.Groups["date"].Value ||
            !DateOnly.TryParseExact(dates[0].GetAttribute("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            !DateOnly.TryParseExact(Text(dates[0]).Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy",
                French, DateTimeStyles.None, out var printedDate) || date != printedDate ||
            date.Year - int.Parse(deposit.Groups["year"].Value, CultureInfo.InvariantCulture) is not (0 or 1))
        {
            throw new InvalidDataException("Le numéro ou la date de dépôt du rapport du Sénat est introuvable.");
        }

        return new SenateReportEdition(Text(titles[0]), date, deposit.Groups["session"].Value);
    }

    private static IEnumerable<(IElement Block, string Text)> HearingSectionBlocks(IElement heading,
        CancellationToken token)
    {
        for (var block = heading.NextElementSibling; block is not null; block = block.NextElementSibling)
        {
            token.ThrowIfCancellationRequested();
            if (block.LocalName is "nav" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
                yield break;

            var text = Text(block);
            if (ContributionLabel().IsMatch(text))
                yield break;

            yield return (block, text);
        }
    }

    private static string Text(INode node) => Normalize(InnerText(node));

    private static string InnerText(INode node) => node switch
    {
        IElement { LocalName: "br" } => " ",
        IElement element => string.Concat(element.ChildNodes.Select(InnerText)),
        IText text => text.TextContent,
        _ => ""
    };

    private static string Normalize(string value) => Whitespace().Replace(value, " ").Trim().Normalize(NormalizationForm.FormC);

    [GeneratedRegex(@"\A/rap/(?<report>[alr](?<year>[0-9]{2})-(?<number>[0-9]{1,4})(?:-[0-9]{1,4}){0,4})/\k<report>[1-9][0-9]{0,3}\.html\z")]
    private static partial Regex AppendixPath();

    [GeneratedRegex(@"\A(?:Rapport(?: général| d’information| d'information)?|Avis) n° *(?<number>[0-9]{1,4}) \((?<session>(?<year>[0-9]{4})-[0-9]{4})\),(?: [^,]{1,80},){0,4} déposé le (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DepositNotice();

    [GeneratedRegex(@"\A#toc[0-9]{1,6}\z")]
    private static partial Regex AppendixAnchor();

    [GeneratedRegex(@"\A(?:néant|aucune personne entendue)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyAppendixLabel();

    [GeneratedRegex(@"\Aliste des personnes (?:auditionnées|entendues(?: (?:et des contributions écrites|dans le cadre des auditions|par (?:le rapporteur|la rapporteure|les rapporteurs|la commission)))?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppendixHeading();

    [GeneratedRegex(@"\A(?:[-–—]\s*)?(?:contributions? écrites?|liste des contributions(?: écrites)?)\s*[:\-–—]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContributionLabel();

    [GeneratedRegex(@"</body>\s*</html>\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlEnding();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private sealed record SenateReportEdition(string Title, DateOnly Date, string Session);

    private sealed record VerifiedAppendix(IDocument Html, IElement Heading, ObservationDocument Document,
        Uri Cover, Uri Anchor, DateOnly DepositedOn, byte[] OriginalDocument) : IDisposable
    {
        public void Dispose() => Html.Dispose();
    }

    private static bool TryReadMinutesPath(string path, out DateOnly week) =>
        DateOnly.TryParseExact(MinutesPath().Match(path).Groups["week"].Value, "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out week) && week.DayOfWeek == DayOfWeek.Monday;

    [GeneratedRegex(@"\A/compte-rendu-commissions/(?<week>[0-9]{8})/[a-z0-9][a-z0-9_-]{0,99}\.html\z")]
    private static partial Regex MinutesPath();
}
