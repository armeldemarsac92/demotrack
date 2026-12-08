using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    private const int ArchiveDayLimit = 31;
    private static readonly DateOnly ArchiveStart = new(1996, 7, 1);
    private static readonly TimeZoneInfo SenateTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static (DateOnly From, DateOnly Through)? ParseArchiveSelector(string selector)
    {
        var dates = selector.Split("..", 2, StringSplitOptions.None);
        if (dates.Length != 2 || !TryReadIsoDate(dates[0], out var from) ||
            !TryReadIsoDate(dates[1], out var through) || from < ArchiveStart ||
            through.DayNumber - from.DayNumber is < 0 or >= ArchiveDayLimit)
            return null;

        return (from, through);
    }

    public async Task<SenateHearingCatalogue> ReadArchivedReportsAsync(DateOnly from, DateOnly through,
        CancellationToken token)
    {
        if (from < ArchiveStart || through.DayNumber - from.DayNumber is < 0 or >= ArchiveDayLimit)
            throw new ArgumentOutOfRangeException(nameof(through));

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SenateTimeZone).DateTime);
        if (through > today)
            throw new InvalidDataException("La fenêtre de dépôt du Sénat se termine dans le futur.");

        var reports = new Dictionary<string, SenateHearingReport>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        var invalidRows = new List<string>();
        using var client = clients.CreateClient(Source);
        for (var session = SessionYear(from); session <= SessionYear(through); session++)
        {
            using var timeout = ReadTimeout(token);
            var current = session == SessionYear(today);
            var sessionLabel = FormattableString.Invariant($"{session:0000}-{session + 1:0000}");
            var path = current ? "/rapports/rapports-information.html" : $"/rapports/rapports-information-{sessionLabel}.html";
            var url = new Uri(Origin, path);
            var bytes = await DownloadAsync(client, url, timeout.Token);
            using var index = await ParseAsync(bytes, timeout.Token);
            var heading = current
                ? "Les rapports d'information"
                : $"Liste des rapports d'information de l'année parlementaire {sessionLabel}";
            var titles = index.QuerySelectorAll("article.page h1.page-title");
            var lists = index.QuerySelectorAll(current ? "article.page #encours + ul" : "article.page .col-md-8 > ul");
            if (titles is not [var title] || Text(title) != heading || lists is not [var list] || list.Children.Length == 0)
                throw new InvalidDataException($"Le catalogue des rapports d’information du Sénat {sessionLabel} est introuvable.");

            var rowNumber = 0;
            foreach (var row in list.Children)
            {
                rowNumber++;
                var location = FormattableString.Invariant($"{sessionLabel}/{rowNumber}");
                var descriptions = row.QuerySelectorAll(":scope > ul.list-links > li");
                if (row.LocalName != "li" || descriptions is not [var description])
                {
                    invalidRows.Add(location);
                    continue;
                }

                var text = Text(description);
                if (text.StartsWith("Note scientifique de l'Office n°", StringComparison.Ordinal))
                    continue;
                var metadata = ArchiveReportDescription().Match(text);
                if (!metadata.Success ||
                    !DateOnly.TryParseExact(metadata.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal),
                        "d MMMM yyyy", French, DateTimeStyles.None, out var date))
                {
                    invalidRows.Add(location);
                    continue;
                }
                if (date < from || date > through)
                    continue;

                // The date follows the primary report link. Later links identify authors, committees or summaries.
                var firstNode = description.ChildNodes.FirstOrDefault(node => Text(node).Length != 0);
                if (metadata.Groups["session"].Value != sessionLabel || SessionYear(date) != session ||
                    firstNode is not IElement { LocalName: "a" } link ||
                    !TryReadOfficialLink(url, link.GetAttribute("href"), out var notice) || notice.Fragment != "" ||
                    NoticePath().Match(notice.AbsolutePath) is not { Success: true } match ||
                    match.Groups["session"].Value != sessionLabel[..4] ||
                    match.Groups["number"].Value.TrimStart('0') != metadata.Groups["number"].Value.TrimStart('0'))
                {
                    invalidRows.Add(location);
                    continue;
                }

                var key = match.Groups["report"].Value;
                var report = new SenateHearingReport(notice, (sessionLabel, date));
                if (conflicts.Contains(key))
                    continue;
                if (!reports.TryAdd(key, report) && reports[key] != report)
                {
                    reports.Remove(key);
                    conflicts.Add(key);
                    invalidRows.Add(location);
                }
            }
        }

        if (reports.Count > ReportLimit)
            throw new InvalidDataException(
                $"Le catalogue indique {reports.Count} rapports pour cette fenêtre, au-delà de la limite de {ReportLimit}. Réduisez la fenêtre de dépôt.");
        return new SenateHearingCatalogue(reports.OrderBy(report => report.Value.ArchivedDeposit?.Date)
            .ThenBy(report => report.Key, StringComparer.Ordinal).Select(report => report.Value).ToArray(), invalidRows);
    }

    private static int SessionYear(DateOnly date) => date.Month >= 10 ? date.Year : date.Year - 1;

    private static bool TryReadIsoDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    [GeneratedRegex(@"\ARapport(?: d['’]information)? n° *(?<number>[0-9]{1,4}) \((?<session>[0-9]{4}-[0-9]{4})\) du (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})(?: - |\z)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveReportDescription();
}
