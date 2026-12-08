using System.Net;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class SenateAffiliationEnrichment(NpgsqlDataSource dataSource, SenatHearingObservations senate,
    SnapshotStore snapshots) : IEnrichmentProvider
{
    public const string Source = "senate-affiliation-search";

    public string Kind => Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var lead = await ProfessionalAffiliationSearchLead.ReadAsync(dataSource, claim.RequestKey, token);
        if (lead is null)
            return new EnrichmentResult("lead-unavailable");

        var search = await senate.SearchAffiliationsAsync(lead.GivenName, lead.FamilyName, token);
        var found = false;
        var incomplete = search.Incomplete;
        foreach (var result in search.Matches)
        {
            SenateHearingEdition edition;
            try
            {
                edition = result.Kind switch
                {
                    SenateHearingSearchKind.Report => await senate.ReadCatalogueReportAsync(new SenateHearingReport(result.Url), token),
                    SenateHearingSearchKind.CommissionMinutes => await senate.ReadCommissionMinutesAsync(result.Url, token),
                    _ => throw new ArgumentOutOfRangeException(nameof(result))
                };
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                incomplete = true;
                continue;
            }

            if (edition.Snapshot is not { } snapshot)
            {
                incomplete = true;
                continue;
            }

            var mentionsLead = lead.IsMentionedIn(snapshot);
            if (!mentionsLead && !await snapshots.HasCurrentScopeAsync(snapshot.Source, edition.Scope, token))
                continue;

            var stored = await snapshots.AcceptSenateSearchResultAsync(snapshot, result.Url, claim, token);
            if (stored.Outcome == "superseded")
                return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));

            found |= mentionsLead && (stored.Outcome is "accepted" or "unchanged");
        }

        return found && !search.Incomplete ? new EnrichmentResult("report-found", TimeSpan.FromDays(30))
            : incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }
}
