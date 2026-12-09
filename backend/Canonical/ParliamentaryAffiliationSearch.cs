using System.Net;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class ParliamentaryAffiliationSearch(NpgsqlDataSource dataSource, SnapshotStore snapshots)
{
    public async Task<EnrichmentResult> ObserveAsync<TReport>(
        EnrichmentClaim claim,
        Func<ProfessionalAffiliationSearchLead, CancellationToken, Task<(IReadOnlyList<TReport> Reports, bool Incomplete)>> search,
        Func<TReport, CancellationToken, Task<ObservationSnapshot?>> read,
        Func<ObservationSnapshot, TReport, EnrichmentClaim, CancellationToken, Task<SnapshotResult>> accept,
        CancellationToken token)
    {
        var lead = await ProfessionalAffiliationSearchLead.ReadAsync(dataSource, claim.RequestKey, token);
        if (lead is null)
            return new EnrichmentResult("lead-unavailable");

        var (reports, incomplete) = await search(lead, token);
        var found = false;
        foreach (var report in reports)
        {
            ObservationSnapshot? snapshot;
            try
            {
                snapshot = await read(report, token);
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                incomplete = true;
                continue;
            }

            if (snapshot?.PublicationScope is not { Length: > 0 } scope)
            {
                incomplete = true;
                continue;
            }

            var mentionsLead = lead.IsMentionedIn(snapshot);
            if (!mentionsLead && !await snapshots.HasCurrentScopeAsync(snapshot.Source, scope, token))
                continue;

            var stored = await accept(snapshot, report, claim, token);
            if (stored.Outcome == "superseded")
                return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));

            found |= mentionsLead && (stored.Outcome is "accepted" or "unchanged");
        }

        return incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(30))
            : found ? new EnrichmentResult("report-found", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }
}
