using System.Net;
using System.Text;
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

        var leads = rows.SelectMany(row =>
            {
                var name = $"{row.GivenName} {row.FamilyName}".ToLowerInvariant();
                var employers = row.EmployerUsageName is { } usageName ? new[] { row.EmployerName, usageName } : [row.EmployerName];
                return employers.Select(employer => new SearchLead(name, ObservationNames.Normalize(employer), row.AfterOn,
                    row.EmployerUsageName is null ? null : EmployerLabelKey(employer)));
            })
            .Where(lead => !string.IsNullOrWhiteSpace(lead.FullName) && lead.Employer.Length > 0)
            .GroupBy(lead => (lead.FullName, lead.Employer, lead.ExactEmployer))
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
                SELECT lead.given_name, lead.family_name, lead.employer_name, lead.after_on, lead.proofs,
                       lead.premise_observation_ids, usage.label AS employer_usage_name
                FROM knowledge.groupe_sos_affiliation_search_lead AS lead
                LEFT JOIN LATERAL (
                    SELECT planned.display_name AS label
                    FROM ingestion.position_observation AS plan
                    JOIN ingestion.organization_observation AS planned
                        ON (planned.batch_id, planned.source_entity_id) = (plan.batch_id, plan.organization_key)
                    JOIN read_model.lobbying_legal_unit_identity_evidence AS verified
                        ON verified.siren = lead.request_key AND verified.canonical_observation_id = ANY(lead.proofs)
                    JOIN ingestion.organization_observation AS registration
                        ON registration.observation_id = verified.alias_observation_id
                    WHERE plan.observation_id = ANY(lead.proofs) AND plan.temporal_status = 'planned'
                      AND read_model.mobility_employer_label_key(planned.display_name) <>
                          read_model.mobility_employer_label_key(registration.display_name)
                      AND read_model.mobility_registry_usage_name_matches(registration.observation_id, planned.display_name, true)
                    LIMIT 1
                ) AS usage ON true
                WHERE lead.request_key = @RequestKey
            )
            SELECT given_name AS GivenName, family_name AS FamilyName, employer_name AS EmployerName,
                   employer_usage_name AS EmployerUsageName, min(after_on) AS AfterOn,
                   inputs.fingerprint AS Fingerprint, inputs.premises AS PremiseObservationIds
            FROM leads CROSS JOIN (
                SELECT sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint,
                       knowledge.professional_affiliation_search_premises(array_agg(premise_observation_ids)) AS premises
                FROM leads
            ) AS inputs
            GROUP BY given_name, family_name, employer_name, employer_usage_name, inputs.fingerprint, inputs.premises
            ORDER BY GivenName, FamilyName, EmployerName, EmployerUsageName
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
            var employerLabel = EmployerLabelKey(role.Organization);
            return leads.Any(lead => publishedOn > lead.AfterOn && lead.FullName == fullName &&
                (lead.ExactEmployer is null ? lead.Employer == employer : lead.ExactEmployer == employerLabel));
        });

    private static string EmployerLabelKey(string label) =>
        string.Join(' ', label.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    private sealed class LeadRow
    {
        public string GivenName { get; init; } = "";
        public string FamilyName { get; init; } = "";
        public string EmployerName { get; init; } = "";
        public string? EmployerUsageName { get; init; }
        public DateOnly AfterOn { get; init; }
        public byte[] Fingerprint { get; init; } = [];
        public long[] PremiseObservationIds { get; init; } = [];
    }

    internal sealed record SearchLead(string FullName, string Employer, DateOnly AfterOn, string? ExactEmployer = null);
}
