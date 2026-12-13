using System.Net;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class SenateAffiliationEnrichment(ParliamentaryAffiliationSearch search, SenatHearingObservations senate,
    SnapshotStore snapshots) : IEnrichmentProvider
{
    public const string Source = "senate-affiliation-search";

    // Each run has time for one search page and two bounded document reads.
    private const int DocumentsPerRun = 2;

    public string Kind => Source;

    public Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token) =>
        search.ObserveAsync<SenateHearingSearchResult, SearchCursor>(claim, SenatHearingObservations.Source,
            report => report.Kind == SenateHearingSearchKind.Report ? SenatHearingObservations.ReadReportScope(report.Url) : null,
            SearchAsync, ReadAsync,
            (snapshot, report, currentClaim, documentaryInput, cancellation) =>
                snapshots.AcceptSenateSearchResultAsync(snapshot, report.Url, currentClaim, documentaryInput, cancellation),
            token);

    private async Task<ParliamentarySearchPage<SenateHearingSearchResult, SearchCursor>> SearchAsync(
        ProfessionalAffiliationSearchLead lead, SearchCursor? cursor, CancellationToken token)
    {
        var incomplete = false;
        if (cursor is null)
        {
            var through = senate.CurrentSearchDate();
            cursor = new(through, SenateHearingSearchKind.Report, 0);
            try
            {
                var preview = await senate.SearchAffiliationsAsync(lead.GivenName, lead.FamilyName, lead.AfterOn, through, token);
                if (!preview.Incomplete && preview.Matches.Count <= DocumentsPerRun)
                    return new(preview.Matches, Incomplete: false);
                cursor = cursor with { Pending = [.. preview.Matches] };
            }
            catch (Exception error) when (UnavailablePage(error))
            {
                // Both category searches independently verify the requested period and result counts.
            }
        }
        else if (cursor.Pending.Length == 0 && cursor.Offset is { } offset)
        {
            SenateAffiliationCategoryPage page;
            try
            {
                page = await senate.ReadAffiliationCategoryPageAsync(lead.GivenName, lead.FamilyName, lead.AfterOn,
                    cursor.Through, cursor.Kind, offset, token);
            }
            catch (Exception error) when (UnavailablePage(error))
            {
                page = new([], null, Incomplete: true);
            }

            var indexChanged = cursor.Total.HasValue && cursor.Total != page.Total ||
                page.ResultIds.Intersect(cursor.SeenResultIds, StringComparer.Ordinal).Any();
            incomplete = page.Incomplete || indexChanged;
            var nextOffset = indexChanged ? null : page.NextOffset;
            cursor = cursor with
            {
                Offset = nextOffset,
                Total = page.Total,
                SeenResultIds = nextOffset.HasValue ? [.. cursor.SeenResultIds, .. page.ResultIds] : [],
                Pending = page.Rows.OfType<SenateHearingSearchResult>().Distinct().ToArray()
            };
        }

        var documents = cursor.Pending.Take(DocumentsPerRun).ToArray();
        var remaining = cursor.Pending.Skip(documents.Length).ToArray();
        SearchCursor? next = cursor.Offset.HasValue || remaining.Length != 0
            ? cursor with { Pending = remaining }
            : cursor.Kind == SenateHearingSearchKind.Report
                ? new(cursor.Through, SenateHearingSearchKind.CommissionMinutes, 0)
                : null;
        return new(documents, incomplete, next);
    }

    private static bool UnavailablePage(Exception error) => error is InvalidDataException or HttpRequestException
        { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone };

    private async Task<ObservationSnapshot?> ReadAsync(SenateHearingSearchResult result, CancellationToken token)
    {
        var edition = result.Kind switch
        {
            SenateHearingSearchKind.Report => await senate.ReadCatalogueReportAsync(new SenateHearingReport(result.Url), token),
            SenateHearingSearchKind.CommissionMinutes => await senate.ReadCommissionMinutesAsync(result.Url, token),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
        return edition.Snapshot;
    }

    private sealed record SearchCursor(DateOnly Through, SenateHearingSearchKind Kind, int? Offset)
    {
        public int? Total { get; init; }
        public string[] SeenResultIds { get; init; } = [];
        public SenateHearingSearchResult[] Pending { get; init; } = [];
    }
}
