using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record ArchivedPublicationWindow(string Selector, DateOnly NextArchiveEnd, int Days)
{
    internal const string ScheduleSelector = "archive";
    internal const string RetryPrefix = "archive-retry:";
    private static readonly DateOnly AssemblyLegislatureStart = new(2024, 7, 18);

    internal static int DaysFor(string source) => source switch
    {
        FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source => 31,
        AssembleeHearingConnector.Source => 7,
        _ => 0
    };

    internal static ArchivedPublicationWindow? Create(string source, DateOnly archiveEnd, DateOnly? firstOpinion,
        int? limit = null)
    {
        var maxDays = Math.Min(DaysFor(source), limit ?? int.MaxValue);
        if (maxDays <= 0 || firstOpinion is not { } cutoff)
            return null;

        var earliestDay = Math.Max(FirstPublicationDay(source), cutoff.DayNumber + 1);
        var days = Math.Min(maxDays, archiveEnd.DayNumber - earliestDay + 1);
        if (days <= 0)
            return null;

        var start = archiveEnd.AddDays(1 - days);
        return new(FormatSelector(source, start, archiveEnd), start.AddDays(-1), days);
    }

    internal static RecentPublicationWindow? Resume(string source, DateOnly today, DateOnly? previouslyCoveredThrough,
        int? limit = null)
    {
        var normalDays = DaysFor(source);
        var maxDays = Math.Min(normalDays, limit ?? int.MaxValue);
        var earliestDay = FirstPublicationDay(source);
        if (maxDays <= 0 || today.DayNumber < earliestDay)
            return null;

        var startDay = Math.Max(earliestDay, today.DayNumber - normalDays + 1);
        if (previouslyCoveredThrough is { } covered && covered < today)
        {
            var nextDay = Math.Max(earliestDay, covered.DayNumber + 1);
            if (nextDay < startDay || limit.HasValue)
                startDay = nextDay;
        }

        var days = Math.Min(maxDays, today.DayNumber - startDay + 1);
        var start = DateOnly.FromDayNumber(startDay);
        var through = start.AddDays(days - 1);
        return new(FormatSelector(source, start, through), through, days);
    }

    private static int FirstPublicationDay(string source) =>
        source == AssembleeHearingConnector.Source ? AssemblyLegislatureStart.DayNumber : DateOnly.MinValue.DayNumber;

    internal static bool PrecedesCatalogue(string source, DateOnly day) => day.DayNumber < FirstPublicationDay(source);

    private static string FormatSelector(string source, DateOnly start, DateOnly end)
    {
        var range = string.Create(CultureInfo.InvariantCulture, $"{start:yyyy-MM-dd}..{end:yyyy-MM-dd}");
        return source == AssembleeHearingConnector.Source ? "publication:" + range : range;
    }
}

internal sealed record RecentPublicationWindow(string Selector, DateOnly Through, int Days);
