using System.Net;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeAffiliationEnrichment(ParliamentaryAffiliationSearch search, AssembleeHearingConnector hearings,
    AssembleeHearingAnalysisEnrichment analysis, SnapshotStore snapshots, TimeProvider clock) : IEnrichmentProvider
{
    public const string Source = "assemblee-affiliation-search";

    private const int ReportsPerRun = 2;

    public string Kind => Source;

    public Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token) =>
        search.ObserveAsync<AssembleeHearingReport, AssemblySearchCursor>(claim, SearchAsync,
            async (report, cancellation) => AssembleeHearingObservations.BuildSnapshot(
                await hearings.ReadReportAsync(report.Key, report, cancellation)),
            (snapshot, _, currentClaim, documentaryInput, cancellation) =>
                snapshots.AcceptAssembleeSearchResultAsync(snapshot, currentClaim, documentaryInput, cancellation),
            token, analysis.ReadPublishedMatchAsync);

    private async Task<ParliamentarySearchPage<AssembleeHearingReport, AssemblySearchCursor>> SearchAsync(
        ProfessionalAffiliationSearchLead lead, AssemblySearchCursor? cursor, CancellationToken token)
    {
        if (cursor is { Pending.Length: > 0 })
        {
            var reports = cursor.Pending.Take(ReportsPerRun).ToArray();
            var remaining = cursor.Pending.Skip(reports.Length).ToArray();
            return new(reports, Incomplete: false, remaining.Length != 0 || cursor.NextPage is not null
                ? cursor with { Pending = remaining }
                : null);
        }

        // Reading the index and its catalogue can take most of one worker lease.
        var through = cursor?.Through ?? AssembleeHearingConnector.CivilDate(clock.GetUtcNow());
        AssemblyHearingSearchResult result;
        try
        {
            result = await hearings.SearchPublishedReportsAsync(lead.GivenName, lead.FamilyName,
                lead.AfterOn, through, cursor?.NextPage, token);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return new([], Incomplete: true);
        }

        var seen = cursor?.SeenResultIds ?? [];
        var indexChanged = cursor?.Total is { } total && total != result.Total ||
            result.ResultIds.Intersect(seen, StringComparer.Ordinal).Any();
        var initialTotal = cursor?.Total ?? result.Total;
        var nextPage = result.NextOffset >= initialTotal ? null : result.NextPage;
        var next = nextPage is not null || result.Reports.Count != 0
            ? new AssemblySearchCursor(through, nextPage, initialTotal,
                nextPage is not null ? seen.Union(result.ResultIds, StringComparer.Ordinal).ToArray() : [], [.. result.Reports])
            : null;
        return new([], result.Incomplete || indexChanged, next);
    }

    private sealed record AssemblySearchCursor(DateOnly Through, Uri? NextPage, int? Total, string[] SeenResultIds,
        AssembleeHearingReport[] Pending);
}
