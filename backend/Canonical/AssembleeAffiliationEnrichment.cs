using System.Net;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class AssembleeAffiliationEnrichment(NpgsqlDataSource dataSource, AssembleeHearingConnector hearings,
    SnapshotStore snapshots) : IEnrichmentProvider
{
    public const string Source = "assemblee-affiliation-search";
    public string Kind => Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var lead = await ProfessionalAffiliationSearchLead.ReadAsync(dataSource, claim.RequestKey, token);
        if (lead is null)
            return new EnrichmentResult("lead-unavailable");

        var search = await hearings.SearchPublishedReportsAsync(lead.GivenName, lead.FamilyName, lead.AfterOn, token);
        var found = false;
        var incomplete = search.Incomplete;
        foreach (var report in search.Reports)
        {
            ObservationSnapshot snapshot;
            try
            {
                var read = await hearings.ReadReportAsync(report.Key, report, token);
                snapshot = AssembleeHearingObservations.BuildSnapshot(read);
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                incomplete = true;
                continue;
            }

            var mentionsLead = lead.IsMentionedIn(snapshot);
            if (!mentionsLead && !await snapshots.HasCurrentScopeAsync(snapshot.Source, report.Key, token))
                continue;

            var stored = await snapshots.AcceptAssembleeSearchResultAsync(snapshot, claim, token);
            if (stored.Outcome == "superseded")
                return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));

            found |= mentionsLead && (stored.Outcome is "accepted" or "unchanged");
        }

        return found && !search.Incomplete ? new EnrichmentResult("report-found", TimeSpan.FromDays(30))
            : incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }
}
