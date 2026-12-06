using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal static class ParliamentarySnapshot
{
    internal static void ValidateDates(SourceDocument document, SourceLease lease, string? exportLastModified = null)
    {
        if (IsOlder(document.PublishedAt, lease.LatestObservedPublishedAt) ||
            IsOlder(exportLastModified, lease.LatestObservedExportLastModified))
        {
            throw new InvalidDataException("L’export parlementaire est antérieur à la dernière photographie validée.");
        }
    }

    private static bool IsOlder(string? current, string? previous) =>
        DateTimeOffset.TryParse(current, CultureInfo.InvariantCulture, DateTimeStyles.None, out var currentDate) &&
        DateTimeOffset.TryParse(previous, CultureInfo.InvariantCulture, DateTimeStyles.None, out var previousDate) &&
        currentDate < previousDate;
}
