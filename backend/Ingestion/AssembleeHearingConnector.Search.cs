using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record AssemblyHearingSearchResult(IReadOnlyList<AssembleeHearingReport> Reports, bool Incomplete);

internal sealed partial class AssembleeHearingConnector
{
    private static readonly Uri SearchUrl = new("https://www2.assemblee-nationale.fr/recherche/resultats_recherche");
    private const int MaxSearchBytes = 2 * 1024 * 1024;
    private const int SearchPageRows = 15;
    private const int MaxSearchReports = 6;

    public async Task<AssemblyHearingSearchResult> SearchPublishedReportsAsync(
        string givenName, string familyName, DateOnly afterOn, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(givenName);
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        var term = $"\"{NormalizeText($"{givenName} {familyName}")}\"";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var bytes = await DownloadAsync(SearchUrl, MaxSearchBytes, timeout.Token, "text/html",
            new FormUrlEncodedContent([new("contenu", term)]));
        if (!HasCompleteHtml(bytes))
            return new([], Incomplete: true);

        using var stream = new MemoryStream(bytes);
        using var page = await new HtmlParser().ParseDocumentAsync(stream, timeout.Token);
        var (candidates, incomplete) = ReadSearchCandidates(page, timeout.Token);
        if (candidates.Count == 0)
            return new([], incomplete);

        var catalogue = await ReadCatalogueArchiveAsync(DateOnly.MinValue, DateOnly.MaxValue, byPublication: true,
            timeout.Token, candidates.Keys.ToHashSet(StringComparer.Ordinal));
        var reports = new List<AssembleeHearingReport>(candidates.Count);
        var indexed = catalogue.Reports.ToDictionary(report => report.Key, StringComparer.Ordinal);
        var today = CivilDate(clock.GetUtcNow());
        foreach (var (key, depositedOn) in candidates)
        {
            if (!indexed.TryGetValue(key, out var report) || report.DepositDate != depositedOn ||
                report.PublishedAt is not { } timestamp)
            {
                incomplete = true;
                continue;
            }

            var publishedOn = CivilDate(timestamp);
            if (publishedOn < depositedOn || publishedOn > today)
                incomplete = true;
            else if (publishedOn > afterOn)
                reports.Add(report);
        }

        var selectedReports = reports.OrderByDescending(report => report.PublishedAt)
            .ThenBy(report => report.Key, StringComparer.Ordinal).Take(MaxSearchReports).ToArray();
        return new(selectedReports, incomplete || reports.Count > MaxSearchReports);
    }

    private static (Dictionary<string, DateOnly> Candidates, bool Incomplete) ReadSearchCandidates(
        IDocument page, CancellationToken token)
    {
        var headings = page.QuerySelectorAll("h1");
        var lists = page.QuerySelectorAll("dl.results");
        var rows = page.QuerySelectorAll("dt.titre");
        var pagination = page.QuerySelector(".pagination-bootstrap, a[rel='next']") is not null;
        if (headings is not [var heading])
            return ([], true);
        if (Text(heading) == "Aucun résultat trouvé pour cette recherche")
            return ([], lists.Length != 0 || rows.Length != 0 || pagination);
        if (Text(heading) != "Résultats de la recherche" || lists is not [var results] || rows.Length > SearchPageRows)
            return ([], true);

        var countLabels = results.ParentElement?.QuerySelectorAll(":scope > p").Select(label => SearchCount().Match(Text(label)))
            .Where(match => match.Success).ToArray();
        var incomplete = pagination || countLabels is not [var count] ||
            !int.TryParse(count.Groups["number"].Value.Replace(" ", ""), NumberStyles.None, CultureInfo.InvariantCulture,
                out var total) || total == 0 || total != rows.Length;
        var dates = new Dictionary<string, DateOnly?>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.ParentElement != results ||
                row.QuerySelectorAll(":scope > a[title='Accédez au document']") is not [var link] ||
                !TryReadOfficialSearchLink(link.GetAttribute("href")?.Trim(), out var url))
            {
                incomplete = true;
                continue;
            }

            var key = ReadSearchReportKey(url);
            if (key is null)
            {
                var editorial = link.QuerySelector(".ezcontent-type") is { } type && Text(type) == "Contenu éditorial";
                if (!editorial && !NonReportResult().IsMatch(Text(link)))
                    incomplete = true;
                continue;
            }

            if (row.NextElementSibling is not { LocalName: "dd" } date || !date.ClassList.Contains("date") ||
                SearchDepositDate().Match(Text(date)) is not { Success: true } match ||
                !DateOnly.TryParseExact(match.Groups["date"].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var depositedOn))
            {
                incomplete = true;
                continue;
            }

            if (!dates.TryAdd(key, depositedOn) && dates[key] != depositedOn)
            {
                dates[key] = null;
                incomplete = true;
            }
        }

        return (dates.Where(hit => hit.Value.HasValue).ToDictionary(hit => hit.Key, hit => hit.Value.GetValueOrDefault(),
            StringComparer.Ordinal), incomplete);
    }

    private static bool TryReadOfficialSearchLink(string? href, out Uri url)
    {
        if (Uri.TryCreate(SearchUrl, href, out var parsed) && parsed.IsDefaultPort && parsed.UserInfo.Length == 0 &&
            parsed.Host is "www.assemblee-nationale.fr" or "www2.assemblee-nationale.fr" &&
            parsed.Scheme is "http" or "https" && parsed.Fragment.Length == 0 &&
            (href == parsed.AbsoluteUri || href == parsed.PathAndQuery))
        {
            url = parsed;
            return true;
        }
        url = null!;
        return false;
    }

    private static string? ReadSearchReportKey(Uri url)
    {
        if (url.Scheme != "https" || url.Query.Length != 0)
            return null;

        const string exportPrefix = "/dyn/opendata/";
        var path = url.AbsolutePath;
        if (path.StartsWith(exportPrefix, StringComparison.Ordinal) && path.EndsWith(".html", StringComparison.Ordinal))
        {
            var key = path[exportPrefix.Length..^".html".Length];
            return IsReportKey(key) ? key : null;
        }

        var legacy = LegacySearchReport().Match(path);
        if (!legacy.Success)
            return null;

        var kind = legacy.Groups["information"].Success ? "RINF" : "RAPP";
        return $"{kind}ANR5L17B{legacy.Groups["number"].Value}{legacy.Groups["division"].Value}";
    }

    [GeneratedRegex(@"\A(?<number>[0-9]+(?: [0-9]{3})*) résultats? trouvés?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SearchCount();

    [GeneratedRegex(@"\ADate de dépôt : (?<date>[0-9]{2}/[0-9]{2}/[0-9]{4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex SearchDepositDate();

    [GeneratedRegex(@"\A(?:N° [0-9]+ )?(?:compte rendu|amendement|question|projet de loi|proposition de loi|proposition de résolution|texte adopté)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonReportResult();

    [GeneratedRegex(@"\A/17/(?:(?:rapports/r|(?<information>rap-info/i))(?<number>[0-9]{4,6})|budget/plf20[0-9]{2}/b(?<number>[0-9]{4,6})(?<division>-t(?:[0-9]{1,6}|[IVXLCDM]{1,15})(?:-a[0-9]{1,6})?)?)\.asp\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex LegacySearchReport();
}
