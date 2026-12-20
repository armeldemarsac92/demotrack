using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Microsoft.AspNetCore.WebUtilities;

namespace Demotrack.Canonical;

internal enum SenateHearingSearchKind { Report, CommissionMinutes }
internal sealed record SenateHearingSearchResult(Uri Url, SenateHearingSearchKind Kind);
internal sealed record SenateHearingSearch(IReadOnlyList<SenateHearingSearchResult> Matches, bool Incomplete);

internal sealed partial class SenatHearingObservations
{
    private const int SearchReportLimit = 3;
    private const int SearchMinutesLimit = 3;
    private const string NoSearchResults = "Il n'y a aucun résultat pour cette recherche.";

    internal DateOnly CurrentSearchDate() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SenateTimeZone).DateTime);

    public Task<SenateHearingSearch> SearchAffiliationsAsync(
        string givenName, string familyName, DateOnly afterOn, CancellationToken token) =>
        SearchAffiliationsAsync(givenName, familyName, afterOn, CurrentSearchDate(), token);

    internal async Task<SenateHearingSearch> SearchAffiliationsAsync(
        string givenName, string familyName, DateOnly afterOn, DateOnly through, CancellationToken token)
    {
        var term = AffiliationSearchTerm(givenName, familyName);
        if (afterOn >= through)
            return new([], Incomplete: false);

        var from = SearchDate(afterOn);
        var until = SearchDate(through);
        var url = new Uri(Origin, $"/basile/rechercheGlobale.do?rch=gs&dp=custom&de={Uri.EscapeDataString(from)}" +
            $"&au={Uri.EscapeDataString(until)}&unk={Uri.EscapeDataString(term)}");
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var page = await ParseAsync(bytes, timeout.Token);

        if (page.QuerySelectorAll("main form[name='rechercheForm']") is not [var form] ||
            !ConfirmsAffiliationSearch(form, "gs", term, from, until))
            throw new InvalidDataException("La page de recherche du Sénat ne confirme pas la requête envoyée.");

        var reports = page.QuerySelectorAll("main #RapportsInfo");
        var minutes = page.QuerySelectorAll("main #AutresCRCom");
        var hasResults = page.QuerySelector("main #resultatRecherche") is not null;
        var explicitlyEmpty = page.QuerySelectorAll("main h3").Any(heading =>
            heading.Closest("#AutresCRCom") is null && Text(heading) == NoSearchResults);
        if (hasResults == explicitlyEmpty || !hasResults && (reports.Length != 0 || minutes.Length != 0))
            throw new InvalidDataException("La liste des résultats de recherche du Sénat est introuvable.");
        if (!hasResults)
            return new([], Incomplete: false);

        var matches = new List<SenateHearingSearchResult>(SearchReportLimit + SearchMinutesLimit);
        var incomplete = reports.Length != 0 && !ReadReportSearchResults(reports, matches, url, timeout.Token);
        if (minutes.Length != 0 && !ReadMinutesSearchResults(minutes, matches, url, afterOn, timeout.Token))
            incomplete = true;
        return new(matches, incomplete);
    }

    private static string AffiliationSearchTerm(string givenName, string familyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(givenName);
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        return $"\"{Normalize(givenName)} {Normalize(familyName)}\"";
    }

    private static bool ConfirmsAffiliationSearch(IElement form, string category, string term, string from, string until) =>
        SearchInputMatches(form, "input[name='rch']", category) &&
        SearchInputMatches(form, "input#f_search_keyword[name='unk']", term) &&
        SearchInputMatches(form, "select[name='dp'] option[selected]", "custom") &&
        SearchInputMatches(form, "input#f_date_period_start[name='de']", from) &&
        SearchInputMatches(form, "input#f_date_period_end[name='au']", until);

    private static bool SearchInputMatches(IElement form, string selector, string value) =>
        form.QuerySelectorAll(selector) is [var input] && input.GetAttribute("value") == value;

    private static string SearchDate(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static bool ReadReportSearchResults(IHtmlCollection<IElement> reports, List<SenateHearingSearchResult> matches,
        Uri url, CancellationToken token)
    {
        if (reports is not [var section] || section.QuerySelectorAll(":scope > ol") is not [var results])
            throw new InvalidDataException("La liste des résultats de rapports du Sénat est introuvable.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var complete = SearchSectionIsComplete(section, results.ChildElementCount, url, "rechercheRapport.do");
        foreach (var row in results.Children)
        {
            token.ThrowIfCancellationRequested();
            var recognized = false;
            if (row.LocalName == "li")
            {
                foreach (var link in row.QuerySelectorAll("a[href]"))
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryReadSearchReportKey(url, link.GetAttribute("href"), out var key))
                        continue;

                    recognized = true;
                    if (!keys.Add(key))
                        continue;
                    if (keys.Count > SearchReportLimit)
                        return false;

                    matches.Add(SearchReport(key));
                }
            }
            complete &= recognized;
        }

        if (keys.Count == 0)
            throw new InvalidDataException("Aucun lien officiel n’est reconnaissable dans les résultats de rapports du Sénat.");
        return complete;
    }

    private static bool ReadMinutesSearchResults(IHtmlCollection<IElement> sections, List<SenateHearingSearchResult> matches,
        Uri page, DateOnly afterOn, CancellationToken token)
    {
        if (sections is not [var section])
            return false;
        var lists = section.QuerySelectorAll(":scope > ol");
        var explicitlyEmpty = section.QuerySelectorAll(":scope > p, :scope > h3").Any(label =>
            Text(label) is NoSearchResults or "0 compte rendu des commissions" or "0 comptes rendus des commissions");
        if (explicitlyEmpty)
            return lists.Length == 0 || lists is [var empty] && empty.ChildElementCount == 0;
        if (lists is not [var results] || results.ChildElementCount == 0)
            return false;

        var paths = new HashSet<string>(StringComparer.Ordinal);
        var complete = SearchSectionIsComplete(section, results.ChildElementCount, page, "rechercheAutresCRCom.do");
        foreach (var row in results.Children)
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadSearchMinutes(row, page, afterOn, out var minute))
            {
                complete = false;
                continue;
            }

            if (minute is null || !paths.Add(minute.Url.AbsolutePath))
                continue;
            if (paths.Count > SearchMinutesLimit)
                return false;
            matches.Add(minute);
        }
        return complete;
    }

    private static bool TryReadSearchReportKey(Uri page, string? href, out string key)
    {
        key = "";
        if (!TryReadOfficialLink(page, href, out var report))
            return false;

        var path = report.AbsolutePath;
        var match = CoverPath().Match(path);
        if (!match.Success)
            match = AppendixPath().Match(path);
        if (!match.Success)
            match = NoticePath().Match(path);
        key = match.Groups["report"].Value;
        return match.Success;
    }

    private static SenateHearingSearchResult SearchReport(string key) =>
        new(new Uri(Origin, $"/rap/{key}/{key}.html"), SenateHearingSearchKind.Report);

    private static bool TryReadSearchMinutes(IElement row, Uri page, DateOnly afterOn,
        out SenateHearingSearchResult? result)
    {
        result = null;
        return ReadBasileResultId(row, page) is { } id && TryReadSearchMinutes(id, afterOn, out result);
    }

    private static bool TryReadSearchMinutes(string id, DateOnly afterOn, out SenateHearingSearchResult? result)
    {
        result = null;
        if (id.Length < 2 || id[0] != 'c' || !TryReadMinutesPath(id[1..], out var week))
            return false;

        // A recently indexed correction can refer to an older week.
        if (afterOn.DayNumber - week.DayNumber < 6)
            result = new(new Uri(Origin, id[1..]), SenateHearingSearchKind.CommissionMinutes);
        return true;
    }

    private static string? ReadBasileResultId(IElement row, Uri page)
    {
        if (row.LocalName != "li" || row.QuerySelectorAll(":scope > h3 > a[href]") is not [var link] ||
            !Uri.TryCreate(page, link.GetAttribute("href"), out var detail) || detail.Fragment != "" ||
            detail.AbsolutePath != "/basile/visio.do" ||
            !TryReadOfficialLink(page, detail.GetLeftPart(UriPartial.Path), out _) ||
            !QueryHelpers.ParseQuery(detail.Query).TryGetValue("id", out var ids) ||
            ids.Count != 1 || string.IsNullOrWhiteSpace(ids[0]))
            return null;
        return ids[0];
    }

    private static bool SearchSectionIsComplete(IElement section, int rowCount, Uri page, string category)
    {
        if (section.QuerySelectorAll(":scope > p > a[href]").Any(link =>
            Uri.TryCreate(page, link.GetAttribute("href"), out var uri) &&
            uri.Scheme == Origin.Scheme && uri.Host == Origin.Host && uri.Port == Origin.Port && uri.UserInfo == "" &&
            uri.AbsolutePath == $"/basile/{category}"))
            return false;

        if (section.QuerySelectorAll(":scope > p.text-muted") is not [var count])
            return false;

        var match = SearchSectionCount().Match(Text(count));
        return match.Success && int.TryParse(match.Groups["shown"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                out var shown) && shown == rowCount && !match.Groups["total"].Success;
    }

    [GeneratedRegex(@"\A(?<shown>[0-9]+) (?:rapports? d'information|comptes? rendus? des commissions)(?: affichés? sur les (?<total>[0-9 ]+) trouvés?)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex SearchSectionCount();
}
