using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeAffiliationEnrichment(ParliamentaryAffiliationSearch search, AssembleeHearingConnector hearings,
    SnapshotStore snapshots) : IEnrichmentProvider
{
    public const string Source = "assemblee-affiliation-search";
    public string Kind => Source;

    public Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token) =>
        search.ObserveAsync<AssembleeHearingReport>(claim,
            async (lead, cancellation) =>
            {
                var result = await hearings.SearchPublishedReportsAsync(lead.GivenName, lead.FamilyName, lead.AfterOn, cancellation);
                return (result.Reports, result.Incomplete);
            },
            async (report, cancellation) => AssembleeHearingObservations.BuildSnapshot(
                await hearings.ReadReportAsync(report.Key, report, cancellation)),
            (snapshot, _, currentClaim, cancellation) =>
                snapshots.AcceptAssembleeSearchResultAsync(snapshot, currentClaim, cancellation),
            token);
}
