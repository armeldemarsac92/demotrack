using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal static class ParliamentarySnapshot
{
    internal static void ValidateDates(SourceDocument document, SourceLease lease, string? exportLastModified = null, bool knownPayload = false)
    {
        var knownDocument = knownPayload || document.Id == (lease.AcceptedDocumentId ?? lease.CurrentDocumentId);
        if (HasStaleDate(document.PublishedAt, lease.LatestObservedPublishedAt, knownDocument) ||
            HasStaleDate(exportLastModified, lease.LatestObservedExportLastModified, knownDocument))
        {
            throw new InvalidDataException("L’export parlementaire est antérieur à la dernière photographie validée ou sa date ne permet pas de le comparer.");
        }
    }

    private static bool HasStaleDate(string? current, string? previous, bool knownDocument)
    {
        if (!DateTimeOffset.TryParse(previous, CultureInfo.InvariantCulture, DateTimeStyles.None, out var previousDate))
        {
            return false;
        }
        return DateTimeOffset.TryParse(current, CultureInfo.InvariantCulture, DateTimeStyles.None, out var currentDate)
            ? currentDate < previousDate
            : !knownDocument;
    }
}
