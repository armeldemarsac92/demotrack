using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Microsoft.AspNetCore.WebUtilities;

namespace Demotrack.Canonical;

internal sealed record SenateAffiliationCategoryPage(
    IReadOnlyList<SenateHearingSearchResult?> Rows, int? NextOffset, bool Incomplete)
{
    public int? Total { get; init; }
    public IReadOnlyList<string> ResultIds { get; init; } = [];
}

internal sealed partial class SenatHearingObservations
{
    private const int CategoryPageSize = 10;

    internal async Task<SenateAffiliationCategoryPage> ReadAffiliationCategoryPageAsync(string givenName,
        string familyName, DateOnly afterOn, DateOnly through, SenateHearingSearchKind kind, int offset,
        CancellationToken token)
    {
        if (offset < 0 || offset % CategoryPageSize != 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var (path, category, heading) = kind switch
        {
            SenateHearingSearchKind.Report => ("/basile/rechercheRapport.do", "rs", "Rapports d'information"),
            SenateHearingSearchKind.CommissionMinutes => ("/basile/rechercheAutresCRCom.do", "cs", "Comptes rendus des commissions"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var term = AffiliationSearchTerm(givenName, familyName);
        var from = SearchDate(afterOn);
        var until = SearchDate(through);
        var start = offset.ToString(CultureInfo.InvariantCulture);
        // The default grouped display samples results from each page, while the pager still advances by ten.
        var url = new Uri(Origin, $"{path}?off={start}&rch={category}&dp=custom&de={Uri.EscapeDataString(from)}" +
            $"&au={Uri.EscapeDataString(until)}&unk={Uri.EscapeDataString(term)}&aff=ens");
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var page = await ParseAsync(bytes, timeout.Token);

        if (page.QuerySelectorAll("main form[name='rechercheForm']") is not [var form] ||
            !ConfirmsAffiliationSearch(form, category, term, from, until) ||
            !SearchInputMatches(form, "input[name='aff']", "ens"))
            return new([], null, Incomplete: true);

        // This link echoes the current offset even on pages where the site omits its pagination.
        if (page.QuerySelectorAll("main a[href^='/basile/abonnement/alerte/creation.do?']") is not [var echo] ||
            echo.ParentElement?.ParentElement is not { } results ||
            !Uri.TryCreate(url, echo.GetAttribute("href"), out var echoed) ||
            echoed.AbsolutePath != "/basile/abonnement/alerte/creation.do" ||
            !TryReadOfficialLink(url, echoed.GetLeftPart(UriPartial.Path), out _) || echoed.Fragment != "")
            return new([], null, Incomplete: true);

        var query = QueryHelpers.ParseQuery(echoed.Query);
        if (!CategoryQueryMatches(query, "rch", category) || !CategoryQueryMatches(query, "_c", term) ||
            !CategoryQueryMatches(query, "dp", "custom") || !CategoryQueryMatches(query, "aff", "ens") ||
            !CategoryQueryMatches(query, "de", afterOn.ToString("yyyyMMdd", CultureInfo.InvariantCulture)) ||
            !CategoryQueryMatches(query, "au", through.ToString("yyyyMMdd", CultureInfo.InvariantCulture)) ||
            !CategoryQueryMatches(query, "off", start))
            return new([], null, Incomplete: true);

        var markers = results.QuerySelectorAll(":scope > #resultatRecherche");
        var lists = results.QuerySelectorAll(":scope > section > ol");
        var pagination = results.QuerySelectorAll(":scope > section > nav[aria-label='Pagination']");
        var empty = results.QuerySelectorAll(":scope > h3").Count(label => Text(label) == NoSearchResults);
        if (empty > 0)
            return new([], null, Incomplete: empty != 1 || offset != 0 || markers.Length != 0 ||
                lists.Length != 0 || pagination.Length != 0)
            { Total = 0 };

        if (markers is not [var marker] || marker.NextElementSibling is not { LocalName: "p" } summary ||
            summary.QuerySelectorAll(":scope > strong") is not [var summaryCount, var summaryDates] ||
            Text(summaryDates) != $"du {from} au {until}" ||
            lists is not [var rows] || rows.ParentElement is not { } section ||
            section.QuerySelectorAll(":scope > h2") is not [var sectionHeading] || Text(sectionHeading) != heading ||
            section.QuerySelectorAll(":scope > p.text-muted") is not [var sectionCount] ||
            !TryReadCategoryCount(summaryCount, kind, summary: true, out var total) ||
            !TryReadCategoryCount(sectionCount, kind, summary: false, out var sectionTotal) ||
            total != sectionTotal)
            return new([], null, Incomplete: true);

        if (offset >= total || rows.ChildElementCount != Math.Min(CategoryPageSize, total - offset) ||
            !CategoryPageNumberMatches(pagination, offset, total))
            return new([], null, Incomplete: true) { Total = total };

        var matches = new List<SenateHearingSearchResult?>(rows.ChildElementCount);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var incomplete = false;
        foreach (var row in rows.Children)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var id = ReadBasileResultId(row, url);
            incomplete |= id is null || !ids.Add(id);
            SenateHearingSearchResult? match = null;
            var valid = kind == SenateHearingSearchKind.Report
                ? TryReadCategoryReport(row, url, out match)
                : id is not null && TryReadSearchMinutes(id, afterOn, out match);
            matches.Add(match);
            incomplete |= !valid;
        }

        int? nextOffset = total - offset > CategoryPageSize ? offset + CategoryPageSize : null;
        return new(matches, nextOffset, incomplete) { Total = total, ResultIds = [.. ids] };
    }

    private static bool CategoryQueryMatches(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string key, string value) =>
        query.TryGetValue(key, out var values) && values.Count == 1 && values[0] == value;

    private static bool CategoryPageNumberMatches(IHtmlCollection<IElement> pagination, int offset, int total) =>
        pagination.Length == 0 ? total <= CategoryPageSize :
        pagination is [var nav] && nav.QuerySelectorAll("li[aria-current='page']") is [var current] &&
        Text(current) == (offset / CategoryPageSize + 1).ToString(CultureInfo.InvariantCulture);

    private static bool TryReadCategoryCount(IElement label, SenateHearingSearchKind kind, bool summary, out int count)
    {
        count = 0;
        var match = CategoryCount().Match(Text(label));
        if (!match.Success || !int.TryParse(match.Groups["count"].Value.Replace(" ", ""),
                NumberStyles.None, CultureInfo.InvariantCulture, out count))
            return false;

        var expected = kind == SenateHearingSearchKind.Report
            ? count == 1 ? "rapport" : "rapports"
            : count == 1 ? "compte rendu des commissions" : "comptes rendus des commissions";
        if (kind == SenateHearingSearchKind.Report && summary)
            expected += " d'information";
        return match.Groups["label"].Value == expected;
    }

    private static bool TryReadCategoryReport(IElement row, Uri page, out SenateHearingSearchResult? result)
    {
        result = null;
        if (row.LocalName != "li")
            return false;
        string? key = null;
        foreach (var link in row.QuerySelectorAll("a[href]"))
        {
            if (!TryReadSearchReportKey(page, link.GetAttribute("href"), out var reportKey))
                continue;
            if (key is not null && key != reportKey)
                return false;
            key = reportKey;
        }

        if (key is null)
            return false;
        result = SearchReport(key);
        return true;
    }

    [GeneratedRegex(@"\A(?<count>[0-9]+(?: [0-9]{3})*) (?<label>.+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CategoryCount();
}
