using System.Net;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class GroupeSosAffiliationEnrichment(NpgsqlDataSource dataSource, GroupeSosNewsConnector news,
    SnapshotStore snapshots, TimeProvider clock) : IEnrichmentProvider
{
    private const int MaxLeads = 100;
    private const int MaxArticles = 3;

    public string Kind => GroupeSosNewsConnector.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var today = AssembleeHearingConnector.CivilDate(clock.GetUtcNow());
        var rows = await ReadLeadsAsync(claim.RequestKey, token);
        if (rows.Count > MaxLeads)
            return new EnrichmentResult("search-capacity", TimeSpan.FromDays(30));

        var leads = rows.Select(row => new SearchLead($"{row.GivenName} {row.FamilyName}".ToLowerInvariant(),
                ObservationNames.Normalize(row.EmployerName), row.AfterOn))
            .Where(lead => !string.IsNullOrWhiteSpace(lead.FullName) && lead.Employer.Length > 0)
            .GroupBy(lead => (lead.FullName, lead.Employer))
            .Select(group => group.MinBy(lead => lead.AfterOn)!)
            .ToArray();
        if (leads.Length == 0)
            return new EnrichmentResult("lead-unavailable");

        var firstCutoff = leads.Min(lead => lead.AfterOn);
        if (firstCutoff >= today)
            return new EnrichmentResult("search-window-pending", TimeSpan.FromDays(1));

        var catalogue = await news.ReadAffiliationCatalogueAsync(firstCutoff.AddDays(1), today, token);
        var candidates = SelectCandidates(catalogue, leads);
        var documentaryInput = new DocumentarySearchInput(rows[0].Fingerprint, rows[0].PremiseObservationIds);
        var documented = false;
        var corrected = false;
        var withdrawn = false;
        var incomplete = false;
        foreach (var candidate in candidates.Take(MaxArticles))
        {
            GroupeSosNewsArticle article;
            try
            {
                article = await news.ReadArticleAsync(candidate, token);
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                incomplete = true;
                continue;
            }

            var matches = HasMatchingAttribution(article.Roles, candidate.PublishedOn, leads);
            var snapshot = GroupeSosNewsObservations.BuildSnapshot(article);
            var stored = await snapshots.AcceptGroupeSosSearchResultAsync(snapshot, claim, documentaryInput, matches, token);
            if (stored.Outcome == "superseded")
                return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));

            documented |= matches && (stored.Outcome is "accepted" or "unchanged");
            corrected |= !matches && stored.Outcome == "accepted";
            withdrawn |= matches && stored.Outcome == "withdrawn";
        }

        return incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(7))
            : candidates.Count > MaxArticles ? new EnrichmentResult("search-capacity", TimeSpan.FromDays(30))
            : documented ? new EnrichmentResult("documented", TimeSpan.FromDays(30))
            : corrected ? new EnrichmentResult("corrected", TimeSpan.FromDays(30))
            : withdrawn ? new EnrichmentResult("withdrawn-article", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }

    private async Task<IReadOnlyList<LeadRow>> ReadLeadsAsync(string requestKey, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = await connection.QueryAsync<LeadRow>(new CommandDefinition("""
            WITH leads AS MATERIALIZED (
                SELECT given_name, family_name, employer_name, after_on, proofs, premise_observation_ids
                FROM knowledge.groupe_sos_affiliation_search_lead WHERE request_key = @RequestKey
            )
            SELECT given_name AS GivenName, family_name AS FamilyName, employer_name AS EmployerName,
                   min(after_on) AS AfterOn, inputs.fingerprint AS Fingerprint, inputs.premises AS PremiseObservationIds
            FROM leads CROSS JOIN (
                SELECT sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint,
                       knowledge.professional_affiliation_search_premises(array_agg(premise_observation_ids)) AS premises
                FROM leads
            ) AS inputs
            GROUP BY given_name, family_name, employer_name, inputs.fingerprint, inputs.premises
            ORDER BY GivenName, FamilyName, EmployerName
            LIMIT @Limit
            """, new { RequestKey = requestKey, Limit = MaxLeads + 1 }, cancellationToken: token));
        return rows.AsList();
    }

    internal static IReadOnlyList<GroupeSosCatalogueEntry> SelectCandidates(IEnumerable<GroupeSosCatalogueEntry> catalogue,
        IReadOnlyList<SearchLead> leads)
    {
        var employers = leads.GroupBy(lead => lead.Employer)
            .Select(group => (Name: $" {group.Key} ", AfterOn: group.Min(lead => lead.AfterOn)))
            .ToArray();

        return catalogue.Where(entry =>
            {
                var title = $" {ObservationNames.Normalize(entry.Title)} ";
                var teaser = $" {ObservationNames.Normalize(entry.Teaser)} ";
                return employers.Any(employer => entry.PublishedOn > employer.AfterOn &&
                    (title.Contains(employer.Name, StringComparison.Ordinal) ||
                     teaser.Contains(employer.Name, StringComparison.Ordinal)));
            })
            .OrderByDescending(entry => entry.PublishedOn)
            .ThenBy(entry => entry.ArticleUrl.AbsoluteUri, StringComparer.Ordinal)
            .Take(MaxArticles + 1)
            .ToArray();
    }

    internal static bool HasMatchingAttribution(IEnumerable<GroupeSosNewsRole> roles, DateOnly publishedOn,
        IReadOnlyList<SearchLead> leads) => roles.Any(role =>
        {
            var fullName = role.Name.Trim(' ').ToLowerInvariant();
            var employer = ObservationNames.Normalize(role.Organization);
            return leads.Any(lead => publishedOn > lead.AfterOn && lead.FullName == fullName && lead.Employer == employer);
        });

    private sealed class LeadRow
    {
        public string GivenName { get; init; } = "";
        public string FamilyName { get; init; } = "";
        public string EmployerName { get; init; } = "";
        public DateOnly AfterOn { get; init; }
        public byte[] Fingerprint { get; init; } = [];
        public long[] PremiseObservationIds { get; init; } = [];
    }

    internal sealed record SearchLead(string FullName, string Employer, DateOnly AfterOn);
}
