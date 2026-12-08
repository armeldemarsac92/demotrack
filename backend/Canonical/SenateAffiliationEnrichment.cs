using System.Net;
using Dapper;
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
        SearchLead? lead;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            lead = await connection.QuerySingleOrDefaultAsync<SearchLead>(new CommandDefinition("""
                SELECT given_name AS GivenName, family_name AS FamilyName, min(after_on) OVER () AS AfterOn
                FROM knowledge.senate_affiliation_search_lead
                WHERE request_key = @RequestKey
                ORDER BY given_name, family_name LIMIT 1
                """, new { claim.RequestKey }, cancellationToken: token));
        }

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

            var mentionsLead = MentionsLead(snapshot, lead);
            if (!mentionsLead && !await snapshots.HasCurrentSenateHearingAsync(edition.Scope, token))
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

    private static bool MentionsLead(ObservationSnapshot snapshot, SearchLead lead)
    {
        var fullName = ObservationNames.Normalize($"{lead.GivenName} {lead.FamilyName}");
        var people = snapshot.Observations.OfType<PersonObservation>().Where(person => person.Evidence.IsPublic
            && ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}") == fullName)
            .Select(person => person.SourceEntityId)
            .ToHashSet(StringComparer.Ordinal);
        return snapshot.Observations.OfType<PositionObservation>().Any(position => position.Evidence.IsPublic
            && people.Contains(position.PersonKey) && position.AffiliationIdentityRole == AffiliationIdentityRole.Mention
            && (position.AffiliationHearingOn ?? position.SourcePublishedOn ?? position.Evidence.ObservedOn) > lead.AfterOn);
    }

    private sealed record SearchLead(string GivenName, string FamilyName, DateOnly AfterOn);
}
