namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    private const int SearchReportLimit = 3;
    private const string NoSearchResults = "Il n'y a aucun résultat pour cette recherche.";

    public async Task<IReadOnlyList<SenateHearingReport>> SearchReportsAsync(
        string givenName, string familyName, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(givenName);
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        var term = $"\"{Normalize(givenName)} {Normalize(familyName)}\"";
        var url = new Uri(Origin, $"/basile/rechercheGlobale.do?rch=gs&radio=dp&dp=20%20ans&unk={Uri.EscapeDataString(term)}");
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var page = await ParseAsync(bytes, timeout.Token);

        var keyword = page.QuerySelector("main form[name='rechercheForm'] input#f_search_keyword[name='unk']");
        if (keyword?.GetAttribute("value") != term)
            throw new InvalidDataException("La page de recherche du Sénat ne confirme pas la requête envoyée.");

        var reports = page.QuerySelectorAll("main #RapportsInfo");
        var hasResults = page.QuerySelector("main #resultatRecherche") is not null;
        var explicitlyEmpty = page.QuerySelectorAll("main h3").Any(heading => Text(heading) == NoSearchResults);
        if (reports.Length == 0 && hasResults != explicitlyEmpty)
            return [];

        if (reports is not [var reportSection] || !hasResults || explicitlyEmpty ||
            reportSection.QuerySelectorAll(":scope > ol") is not [var results])
            throw new InvalidDataException("La liste des résultats de recherche du Sénat est introuvable.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<SenateHearingReport>(SearchReportLimit);
        foreach (var link in results.QuerySelectorAll(":scope > li a[href]"))
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (!TryReadOfficialLink(url, link.GetAttribute("href"), out var report))
                continue;

            var path = report.AbsolutePath;
            var match = CoverPath().Match(path);
            if (!match.Success)
                match = AppendixPath().Match(path);
            if (!match.Success)
                match = NoticePath().Match(path);

            var key = match.Groups["report"].Value;
            if (!match.Success || !keys.Add(key))
                continue;

            matches.Add(new SenateHearingReport(new Uri(Origin, $"/rap/{key}/{key}.html")));
            if (matches.Count == SearchReportLimit)
                break;
        }

        return matches.Count > 0 ? matches
            : throw new InvalidDataException("Aucun lien officiel n’est reconnaissable dans les résultats de rapports du Sénat.");
    }
}
