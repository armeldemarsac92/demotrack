using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record AssemblyHearingSearchResult(IReadOnlyList<AssembleeHearingReport> Reports, bool Incomplete)
{
    public Uri? NextPage { get; init; }
    public int? NextOffset { get; init; }
    public int? Total { get; init; }
    public IReadOnlyList<string> ResultIds { get; init; } = [];
}

internal sealed partial class AssembleeHearingConnector
{
    private static readonly Uri SearchUrl = new("https://www2.assemblee-nationale.fr/recherche/resultats_recherche");
    private const int MaxSearchBytes = 2 * 1024 * 1024;
    private const int GeneralPageRows = 15;
    private const int ReportPageRows = 10;
    private const string SearchEchoPrefix = "Votre recherche porte sur :";

    public Task<AssemblyHearingSearchResult> SearchPublishedReportsAsync(
        string givenName, string familyName, DateOnly afterOn, CancellationToken token) =>
        SearchPublishedReportsAsync(givenName, familyName, afterOn, CivilDate(clock.GetUtcNow()), null, token);

    public async Task<AssemblyHearingSearchResult> SearchPublishedReportsAsync(
        string givenName, string familyName, DateOnly afterOn, DateOnly through, Uri? page, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(givenName);
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        var term = $"\"{NormalizeText($"{givenName} {familyName}")}\"";
        var offset = 0;
        var query = "";
        if (page is not null && !TryReadReportPageLink(page.OriginalString, term, out page, out offset, out query))
            return new([], Incomplete: true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var bytes = await DownloadAsync(page ?? SearchUrl, MaxSearchBytes, timeout.Token, "text/html",
            page is null ? new FormUrlEncodedContent([new("contenu", term)]) : null);
        if (!HasCompleteHtml(bytes))
            return new([], Incomplete: true);

        using var stream = new MemoryStream(bytes);
        using var document = await new HtmlParser().ParseDocumentAsync(stream, timeout.Token);
        if (document.QuerySelectorAll("h1") is not [var heading])
            return new([], Incomplete: true);

        var lists = document.QuerySelectorAll("dl.results");
        var rows = document.QuerySelectorAll("dt.titre");
        var pagers = document.QuerySelectorAll(".pagination-bootstrap");
        var hasPagination = pagers.Length != 0 || document.QuerySelector("a[rel='next']") is not null;
        if (page is null && Text(heading) == "Aucun résultat trouvé pour cette recherche")
        {
            return new([], lists.Length != 0 || rows.Length != 0 || hasPagination ||
                document.QuerySelector(".alert-info") is not null ||
                document.QuerySelectorAll("p").Any(label => SearchCount().IsMatch(Text(label))) ||
                !MatchesSearchEcho(document.QuerySelectorAll("p"), term, required: false));
        }

        if (Text(heading) != "Résultats de la recherche" || lists is not [var results] ||
            results.ParentElement is not { } container)
            return new([], Incomplete: true);

        var labels = container.QuerySelectorAll(":scope > p");
        var total = ReadSearchTotal(labels);
        var facets = results.QuerySelectorAll(".alert-info");
        var incomplete = false;
        Uri? nextPage = null;
        if (page is null)
        {
            if (!MatchesSearchEcho(labels, term, required: true))
                return new([], Incomplete: true);

            var reportFacets = results.QuerySelectorAll(".alert-info a")
                .Where(link => Text(link).StartsWith("Rapports (", StringComparison.Ordinal)).ToArray();
            if (facets.Length == 1 && reportFacets is [var facet] &&
                ReadCount(ReportFacetCount().Match(Text(facet))) is { } facetTotal &&
                total is { } generalTotal && facetTotal <= generalTotal &&
                TryReadReportPageLink(facet.GetAttribute("href")?.Trim(), term, out var facetUrl, out var facetOffset, out _) &&
                facetOffset == 0)
                return new([], Incomplete: false) { NextPage = facetUrl, NextOffset = 0, Total = facetTotal };

            if (rows.Length > GeneralPageRows)
                return new([], Incomplete: true);

            incomplete = hasPagination || reportFacets.Length != 0 || total != rows.Length;
        }
        else
        {
            if (total is not { } reportTotal || facets is not [var selected] ||
                !ConfirmsReportPage(selected, term, offset, reportTotal) ||
                !MatchesSearchEcho(labels, term, required: false))
                return new([], Incomplete: true);

            if (offset >= reportTotal || rows.Length != Math.Min(ReportPageRows, reportTotal - offset) ||
                !TryReadPageLinks(pagers, term, query, offset, reportTotal, out nextPage))
                return new([], Incomplete: true) { Total = reportTotal };

            incomplete = nextPage is null && reportTotal - offset > ReportPageRows;
        }

        var (candidates, resultIds, invalidRows) = ReadSearchCandidates(results, rows, page is not null, timeout.Token);
        incomplete |= invalidRows;
        var coverage = new AssemblyHearingSearchResult([], incomplete)
        {
            NextPage = nextPage,
            NextOffset = nextPage is null ? null : offset + ReportPageRows,
            Total = page is null ? null : total,
            ResultIds = resultIds
        };
        if (candidates.Count == 0)
            return coverage;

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
            else if (publishedOn > afterOn && publishedOn <= through)
                reports.Add(report);
        }

        var selectedReports = reports.OrderByDescending(report => report.PublishedAt)
            .ThenBy(report => report.Key, StringComparer.Ordinal).ToArray();
        return coverage with { Reports = selectedReports, Incomplete = incomplete };
    }

    private static bool MatchesSearchEcho(IEnumerable<IElement> labels, string term, bool required)
    {
        var echoes = labels.Select(Text).Where(text => text.StartsWith(SearchEchoPrefix, StringComparison.Ordinal)).ToArray();
        return echoes.Length == 0 ? !required : echoes is [var echo] && echo == $"{SearchEchoPrefix} {term}";
    }

    private static int? ReadSearchTotal(IEnumerable<IElement> labels)
    {
        var counts = labels.Select(label => (Label: label, Count: SearchCount().Match(Text(label))))
            .Where(candidate => candidate.Count.Success).ToArray();
        if (counts is not [var count])
            return null;

        var strong = count.Label.QuerySelectorAll(":scope > strong");
        return strong is [var number] && Text(number) == count.Count.Groups["number"].Value ? ReadCount(count.Count) : null;
    }

    private static int? ReadCount(Match match) =>
        match.Success && int.TryParse(match.Groups["number"].Value.Replace(" ", ""), NumberStyles.None,
            CultureInfo.InvariantCulture, out var count) && count > 0 ? count : null;

    private static bool ConfirmsReportPage(IElement facets, string term, int offset, int total)
    {
        var labels = facets.QuerySelectorAll(".disabled").Select(Text).ToArray();
        var relevanceLinks = facets.QuerySelectorAll("a[href]")
            .Where(link => Text(link) == "Trier par pertinence").ToArray();
        return labels.Count(label => label == "17e législature (X)") == 1 &&
            labels.Count(label => label == "Trier par date (X)") == 1 &&
            labels.Where(label => label.StartsWith("Rapports (", StringComparison.Ordinal)).ToArray() is [var reports] &&
            ReadCount(ReportFacetCount().Match(reports)) == total &&
            relevanceLinks is [var relevance] &&
            TryReadSearchParameters(relevance.GetAttribute("href")?.Trim(), out _, out var parameters) &&
            parameters.Count == 3 && parameters.GetValueOrDefault("legislature") == "17" &&
            parameters.GetValueOrDefault("tri") == "pertinence" && parameters.TryGetValue("query", out var state) &&
            MatchesSearchState(state, $"typeDocument:\"rapport\" AND {ContentQuery(term)}", offset);
    }

    private static bool TryReadPageLinks(IHtmlCollection<IElement> pagers, string term, string query, int offset,
        int total, out Uri? nextPage)
    {
        nextPage = null;
        if (pagers.Length == 0)
            return offset == 0;
        if (pagers.Length > 2)
            return false;

        var expected = (offset / ReportPageRows + 1).ToString(CultureInfo.InvariantCulture);
        foreach (var pager in pagers)
        {
            if (pager.QuerySelectorAll("li.active span.current") is not [var active] || Text(active) != expected)
                return false;

            foreach (var link in pager.QuerySelectorAll("li a[href]"))
            {
                if (!TryReadReportPageLink(link.GetAttribute("href")?.Trim(), term, out var target, out var targetOffset,
                        out var targetQuery) || targetOffset >= total || targetQuery != query)
                    return false;

                if (targetOffset == offset + ReportPageRows)
                {
                    if (nextPage is not null && nextPage.AbsoluteUri != target.AbsoluteUri)
                        return false;
                    nextPage = target;
                }
            }
        }

        return true;
    }

    private static bool TryReadReportPageLink(string? href, string term, out Uri url, out int offset, out string query)
    {
        offset = 0;
        query = "";
        if (!TryReadSearchParameters(href, out url, out var parameters))
            return false;

        if (parameters.Count != (parameters.ContainsKey("offset") ? 5 : 4) ||
            parameters.GetValueOrDefault("legislature") != "17" || parameters.GetValueOrDefault("tri") != "date" ||
            parameters.GetValueOrDefault("typeDoc") != "rapport" || !parameters.TryGetValue("query", out var encodedQuery))
            return false;

        if (parameters.TryGetValue("offset", out var offsetText) &&
            (!int.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
                offset % ReportPageRows != 0 || offsetText != offset.ToString(CultureInfo.InvariantCulture)))
            return false;

        if (!MatchesSearchState(encodedQuery, ContentQuery(term), 0))
            return false;

        query = encodedQuery;
        return true;
    }

    private static bool TryReadSearchParameters(string? href, out Uri url, out Dictionary<string, string> parameters)
    {
        parameters = new(StringComparer.Ordinal);
        if (!TryReadOfficialSearchLink(href, out url) || url.Scheme != SearchUrl.Scheme || url.Host != SearchUrl.Host ||
            url.AbsolutePath != SearchUrl.AbsolutePath || url.Query.Length is 0 or > 4096)
            return false;

        foreach (var pair in url.Query[1..].Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts is not [var key, var value] || !parameters.TryAdd(key, value))
                return false;
        }

        return true;
    }

    private static string ContentQuery(string term) => $"contenu:(\"\" AND {term})";

    private static bool MatchesSearchState(string encodedQuery, string expectedQuery, int offset)
    {
        var base64 = Uri.UnescapeDataString(encodedQuery);
        if (encodedQuery.Contains('+') || base64.Any(char.IsWhiteSpace))
            return false;

        try
        {
            using var state = JsonDocument.Parse(Convert.FromBase64String(base64));
            var root = state.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var start = Property(root, "start");
            var matchesOffset = start.ValueKind == JsonValueKind.String
                ? start.GetString() == offset.ToString(CultureInfo.InvariantCulture)
                : start.ValueKind == JsonValueKind.Number && start.TryGetInt32(out var startOffset) && startOffset == offset;

            var keys = root.EnumerateObject().Select(property => property.Name).ToArray();
            return matchesOffset && keys.Distinct(StringComparer.Ordinal).Count() == keys.Length &&
                String(root, "q") == expectedQuery && String(root, "fq") == "" &&
                Property(root, "rows") is { ValueKind: JsonValueKind.Number } rows &&
                rows.TryGetInt32(out var rowCount) && rowCount == ReportPageRows;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    private static (Dictionary<string, DateOnly> Candidates, IReadOnlyList<string> ResultIds, bool Incomplete)
        ReadSearchCandidates(IElement results, IEnumerable<IElement> rows, bool reportsOnly, CancellationToken token)
    {
        var incomplete = false;
        var resultIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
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
                if (reportsOnly || !editorial && !NonReportResult().IsMatch(Text(link)))
                    incomplete = true;
                continue;
            }

            if (seenIds.Add(url.AbsolutePath))
                resultIds.Add(url.AbsolutePath);
            else if (reportsOnly)
                incomplete = true;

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
            StringComparer.Ordinal), resultIds, incomplete);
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

        var kind = legacy.Groups["information"].Success ? "RINF" : legacy.Groups["opinion"].Success ? "AVIS" : "RAPP";
        return $"{kind}ANR5L17B{legacy.Groups["number"].Value}{legacy.Groups["division"].Value}";
    }

    [GeneratedRegex(@"\A(?<number>[0-9]+(?: [0-9]{3})*) résultats? trouvés?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SearchCount();

    [GeneratedRegex(@"\ARapports \((?<number>[0-9]+(?: [0-9]{3})*)\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReportFacetCount();

    [GeneratedRegex(@"\ADate de dépôt : (?<date>[0-9]{2}/[0-9]{2}/[0-9]{4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex SearchDepositDate();

    [GeneratedRegex(@"\A(?:N° [0-9]+ )?(?:compte rendu|amendement|question|projet de loi|proposition de loi|proposition de résolution|texte adopté)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonReportResult();

    [GeneratedRegex(@"\A/17/(?:(?<information>rap-info/i)(?<number>[0-9]{4,6})|(?:rapports/r|budget/plf20[0-9]{2}/(?:b|(?<opinion>a)))(?<number>[0-9]{4,6})(?<division>-t(?:[0-9]{1,6}|[IVXLCDM]{1,15})(?:-a[0-9]{1,6})?)?)\.asp\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex LegacySearchReport();
}
