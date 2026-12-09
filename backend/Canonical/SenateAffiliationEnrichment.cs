using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class SenateAffiliationEnrichment(ParliamentaryAffiliationSearch search, SenatHearingObservations senate,
    SnapshotStore snapshots) : IEnrichmentProvider
{
    public const string Source = "senate-affiliation-search";

    public string Kind => Source;

    public Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token) =>
        search.ObserveAsync<SenateHearingSearchResult>(claim,
            async (lead, cancellation) =>
            {
                var result = await senate.SearchAffiliationsAsync(lead.GivenName, lead.FamilyName, lead.AfterOn, cancellation);
                return (result.Matches, result.Incomplete);
            },
            ReadAsync,
            (snapshot, report, currentClaim, cancellation) =>
                snapshots.AcceptSenateSearchResultAsync(snapshot, report.Url, currentClaim, cancellation),
            token);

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
}
