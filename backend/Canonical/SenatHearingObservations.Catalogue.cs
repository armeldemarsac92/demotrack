using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Canonical;

internal sealed record SenateHearingReport(Uri Url, (string Session, DateOnly Date)? ArchivedDeposit = null);
internal sealed record SenateHearingCatalogue(IReadOnlyList<SenateHearingReport> Reports, IReadOnlyList<string> InvalidRows);
internal sealed record SenateHearingEdition(string Scope, ObservationSnapshot? Snapshot,
    bool AnalysisRequested = false, SenateHearingAnalysisDocument? AnalysisInput = null);

internal sealed partial class SenatHearingObservations
{
    private static readonly Uri CatalogueUrl = new(OfficialSite + "/rapports/derniers-rapports.html");
    private const int ReportLimit = 64;

    public async Task<SenateHearingCatalogue> ReadRecentReportsAsync(CancellationToken token)
    {
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, CatalogueUrl, timeout.Token);
        using var catalogue = await ParseAsync(bytes, timeout.Token);
        var lists = catalogue.QuerySelectorAll("article.page ol.list-group.list-group-flush");
        var rows = lists.Length == 1 ? lists[0].Children : null;
        if (rows is null || rows.Length is 0 or > ReportLimit)
            throw new InvalidDataException("La liste des derniers rapports du Sénat est absente ou dépasse la limite de collecte.");

        var reports = new Dictionary<string, Uri>(StringComparer.Ordinal);
        var invalidRows = new List<string>();
        var rowNumber = 0;
        foreach (var row in rows)
        {
            rowNumber++;
            if (row.LocalName != "li" || !row.ClassList.Contains("list-group-item") ||
                row.QuerySelector("h2.list-group-title") is null)
            {
                invalidRows.Add(rowNumber.ToString(CultureInfo.InvariantCulture));
                continue;
            }

            var links = row.QuerySelectorAll("a");
            var candidates = links.Select(link => ReadCatalogueLink(link.GetAttribute("href")))
                .OfType<(Uri Url, string Key, bool Cover)>().Distinct().ToArray();
            if (candidates.Select(candidate => candidate.Key).Distinct(StringComparer.Ordinal).Count() > 1 ||
                candidates.Length == 0 && links.Any(link => ReportLabel().IsMatch(Text(link))))
            {
                invalidRows.Add(rowNumber.ToString(CultureInfo.InvariantCulture));
                continue;
            }

            foreach (var (url, key, cover) in candidates)
            {
                if (cover || !reports.ContainsKey(key))
                    reports[key] = url;
            }
        }

        if (reports.Count == 0)
            throw new InvalidDataException("Aucun lien de rapport du Sénat n’est reconnaissable dans le catalogue.");
        return new SenateHearingCatalogue(reports.Values.Select(url => new SenateHearingReport(url)).ToArray(), invalidRows);
    }

    private static (Uri Url, string Key, bool Cover)? ReadCatalogueLink(string? href)
    {
        if (!TryReadOfficialLink(CatalogueUrl, href, out var url) || url.Fragment != "")
            return null;

        var cover = CoverPath().Match(url.AbsolutePath);
        var report = cover.Success ? cover : NoticePath().Match(url.AbsolutePath);
        return report.Success ? (url, report.Groups["report"].Value, cover.Success) : null;
    }

    internal static string? ReadReportScope(Uri url) => ReadCatalogueLink(url.AbsoluteUri) is { } report
        ? $"{report.Key}:hearings" : null;

    public async Task<SenateHearingEdition> ReadCatalogueReportAsync(SenateHearingReport entry, CancellationToken token,
        Func<string, SenateHearingAnalysisSelection?>? selectAnalysis = null)
    {
        var report = entry.Url;
        if (!TryReadOfficialLink(CatalogueUrl, report.AbsoluteUri, out _) || report.Fragment != "" ||
            !(CoverPath().IsMatch(report.AbsolutePath) || NoticePath().IsMatch(report.AbsolutePath)))
            throw new InvalidDataException("Le lien de collecte ne désigne pas un rapport officiel du Sénat.");

        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var notice = NoticePath().Match(report.AbsolutePath);
        var reportUrl = notice.Success
            ? await ReadNoticeCoverAsync(client, report, notice.Groups["report"].Value, timeout.Token)
            : report;
        var path = CoverPath().Match(reportUrl.AbsolutePath);
        var scope = $"{path.Groups["report"].Value}:hearings";
        var coverBytes = await DownloadAsync(client, reportUrl, timeout.Token);
        using var cover = await ParseAsync(coverBytes, timeout.Token);
        var archiveSession = entry.ArchivedDeposit?.Session;
        var edition = ReadEdition(cover, reportUrl, path, archiveSession);
        if (entry.ArchivedDeposit is { } deposit && edition.Date != deposit.Date)
            throw new InvalidDataException("La date de dépôt de la couverture diffère de celle du catalogue du Sénat.");

        var contents = cover.QuerySelectorAll(".page-content section.section #toc");
        if (contents.Length == 0)
        {
            if (IsUnpaginatedConferenceReport(cover, reportUrl))
                return new SenateHearingEdition(scope, null);
            if (ReadIntegralPdfLink(cover, reportUrl, path) is { } pdf)
                return new SenateHearingEdition(scope,
                    await ReadPdfAppendixAsync(client, reportUrl, pdf, scope, edition, path, timeout.Token));
        }
        if (contents is not [var toc] || toc.QuerySelector("li > a[href]") is null)
            throw new InvalidDataException("Le sommaire officiel du rapport du Sénat est introuvable.");

        var entries = toc.QuerySelectorAll("li > a").Select(link =>
            (Title: Text(link), Href: link.GetAttribute("href"))).ToArray();
        var links = entries.Where(link => AppendixHeading().IsMatch(link.Title)).Distinct().ToArray();
        if (links.Length == 0)
        {
            if (entries.Any(link => PossibleHearingHeading().IsMatch(link.Title) || !IsNativeSectionLink(reportUrl, link.Href)))
                return new SenateHearingEdition(scope, null);

            var document = SenateDocument(scope, (edition.Title, edition.Date), edition.Title, reportUrl, coverBytes);
            return new SenateHearingEdition(scope, BuildSnapshot(scope, document, reportUrl, reportUrl, [], edition.Date));
        }
        if (links is not [var appendix] || !TryReadOfficialLink(reportUrl, appendix.Href, out var linked) ||
            !AppendixAnchor().IsMatch(linked.Fragment) ||
            AppendixPath().Match(linked.AbsolutePath).Groups["report"].Value != path.Groups["report"].Value)
            throw new InvalidDataException("Le sommaire du Sénat ne désigne pas une annexe d’auditions unique du rapport.");

        var selection = selectAnalysis?.Invoke(linked.AbsolutePath);
        using var verified = await ReadVerifiedAppendixAsync(client, reportUrl, linked, appendix.Title, edition, path,
            timeout.Token, archiveSession);
        if (selection is not null)
            return new SenateHearingEdition(scope, null, AnalysisRequested: true,
                AnalysisInput: ReadAnalysisInput(verified, selection, timeout.Token));

        return new SenateHearingEdition(scope, ReadAppendix(verified, timeout.Token));
    }

    private static bool IsNativeSectionLink(Uri reportUrl, string? href) =>
        TryReadOfficialLink(reportUrl, href, out var link) && AppendixAnchor().IsMatch(link.Fragment) &&
        (link.AbsolutePath == reportUrl.AbsolutePath ||
            link.AbsolutePath == reportUrl.AbsolutePath[..^5] + "0.html" ||
            AppendixPath().Match(link.AbsolutePath).Groups["report"].Value == CoverPath().Match(reportUrl.AbsolutePath).Groups["report"].Value);

    private static bool IsUnpaginatedConferenceReport(IDocument cover, Uri reportUrl)
    {
        var sections = cover.QuerySelectorAll(".page-content section.section")
            .Where(section => section.QuerySelector(":scope > nav.page-pagination .dropdown-menu") is not null).ToArray();
        if (sections is not [var main] || main.QuerySelector("nav.page-pagination a.page-link") is not null ||
            !main.QuerySelectorAll(":scope > p").Any(paragraph =>
                ConferenceReportLabel().IsMatch(Text(paragraph))))
            return false;

        var formats = main.QuerySelectorAll("nav.page-pagination .dropdown-menu a.dropdown-item[href]");
        if (formats.Any(format => format.GetAttribute("href")!.EndsWith("_mono.html", StringComparison.OrdinalIgnoreCase)))
            return false;
        return formats.Any(format => Text(format) == "PDF" &&
            TryReadOfficialLink(reportUrl, format.GetAttribute("href"), out var pdf) && pdf.Fragment == "" &&
            pdf.AbsolutePath.StartsWith(reportUrl.AbsolutePath[..^5], StringComparison.Ordinal) &&
            ReportPdfSuffix().IsMatch(pdf.AbsolutePath[reportUrl.AbsolutePath[..^5].Length..]));
    }

    private static async Task<Uri> ReadNoticeCoverAsync(HttpClient client, Uri notice, string report,
        CancellationToken token)
    {
        var bytes = await DownloadAsync(client, notice, token);
        using var html = await ParseAsync(bytes, token);
        var links = html.QuerySelectorAll("head link[rel='canonical']");
        if (links is not [var canonical] || !TryReadOfficialLink(notice, canonical.GetAttribute("href"), out var cover) ||
            cover.Fragment != "" || CoverPath().Match(cover.AbsolutePath).Groups["report"].Value != report)
            throw new InvalidDataException("La notice du Sénat ne désigne pas la couverture officielle du rapport.");
        return cover;
    }

    private static bool TryReadOfficialLink(Uri page, string? href, out Uri link)
    {
        if (!string.IsNullOrWhiteSpace(href) && Uri.TryCreate(page, href, out var resolved) &&
            resolved.Scheme == Origin.Scheme && resolved.Host == Origin.Host && resolved.Port == Origin.Port &&
            resolved.UserInfo == "" && resolved.Query == "")
        {
            link = resolved;
            return true;
        }

        link = null!;
        return false;
    }

    [GeneratedRegex(@"\A(?:Rapport|Avis)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReportLabel();

    [GeneratedRegex(@"\Aau nom de la commission mixte paritaire\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConferenceReportLabel();

    [GeneratedRegex(@"\b(?:personnes (?:entendues|auditionnées)|auditions?|personnalités entendues)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PossibleHearingHeading();

    [GeneratedRegex(@"\A[0-9]{0,4}\.pdf\z")]
    private static partial Regex ReportPdfSuffix();

    [GeneratedRegex(@"\A/rap/(?<report>[alr](?<year>[0-9]{2})-(?<number>[0-9]{1,4})(?:-[0-9]{1,4}){0,4})/\k<report>\.html\z")]
    private static partial Regex CoverPath();

    [GeneratedRegex(@"\A/notice-rapport/(?<session>[0-9]{4})/(?<report>[alr](?<year>[0-9]{2})-(?<number>[0-9]{1,4})(?:-[0-9]{1,4}){0,4})-notice\.html\z")]
    private static partial Regex NoticePath();
}
