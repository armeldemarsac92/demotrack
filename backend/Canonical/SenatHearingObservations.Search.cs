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

    public async Task<SenateHearingSearch> SearchAffiliationsAsync(
        string givenName, string familyName, DateOnly afterOn, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(givenName);
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        var term = $"\"{Normalize(givenName)} {Normalize(familyName)}\"";
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SenateTimeZone).DateTime);
        if (afterOn >= today)
            return new([], Incomplete: false);

        var from = SearchDate(afterOn);
        var until = SearchDate(today);
        var url = new Uri(Origin, $"/basile/rechercheGlobale.do?rch=gs&dp=custom&de={Uri.EscapeDataString(from)}" +
            $"&au={Uri.EscapeDataString(until)}&unk={Uri.EscapeDataString(term)}");
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var page = await ParseAsync(bytes, timeout.Token);

        if (page.QuerySelectorAll("main form[name='rechercheForm']") is not [var form] ||
            form.QuerySelector("input#f_search_keyword[name='unk']")?.GetAttribute("value") != term ||
            form.QuerySelectorAll("select[name='dp'] option[selected]") is not [var period] || period.GetAttribute("value") != "custom" ||
            form.QuerySelector("input#f_date_period_start[name='de']")?.GetAttribute("value") != from ||
            form.QuerySelector("input#f_date_period_end[name='au']")?.GetAttribute("value") != until)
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
                    if (!TryReadOfficialLink(url, link.GetAttribute("href"), out var report))
                        continue;

                    var path = report.AbsolutePath;
                    var match = CoverPath().Match(path);
                    if (!match.Success)
                        match = AppendixPath().Match(path);
                    if (!match.Success)
                        match = NoticePath().Match(path);
                    if (!match.Success)
                        continue;

                    recognized = true;
                    var key = match.Groups["report"].Value;
                    if (!keys.Add(key))
                        continue;
                    if (keys.Count > SearchReportLimit)
                        return false;

                    matches.Add(new SenateHearingSearchResult(new Uri(Origin, $"/rap/{key}/{key}.html"), SenateHearingSearchKind.Report));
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
            if (row.LocalName != "li" || row.QuerySelectorAll(":scope > h3 > a[href]") is not [var link] ||
                !Uri.TryCreate(page, link.GetAttribute("href"), out var detail) || detail.Fragment != "" ||
                detail.AbsolutePath != "/basile/visio.do" ||
                !TryReadOfficialLink(page, detail.GetLeftPart(UriPartial.Path), out _) ||
                !QueryHelpers.ParseQuery(detail.Query).TryGetValue("id", out var ids) ||
                ids.Count != 1 || ids[0] is not { Length: > 1 } id || id[0] != 'c' ||
                !TryReadMinutesPath(id[1..], out var week))
            {
                complete = false;
                continue;
            }
            // The search index can return a recently published document for an older week.
            if (afterOn.DayNumber - week.DayNumber >= 6)
                continue;
            if (!paths.Add(id[1..]))
                continue;
            if (paths.Count > SearchMinutesLimit)
                return false;

            matches.Add(new SenateHearingSearchResult(new Uri(Origin, id[1..]), SenateHearingSearchKind.CommissionMinutes));
        }
        return complete;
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
