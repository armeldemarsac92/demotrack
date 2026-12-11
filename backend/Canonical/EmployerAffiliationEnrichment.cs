using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class EmployerAffiliationEnrichment(NpgsqlDataSource dataSource, EmployerAffiliationConnector connector,
    SnapshotStore snapshots, TimeProvider clock) : IEnrichmentProvider
{
    private const string MappingVersion = "rules:1";
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public string Kind => EmployerAffiliationConnector.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        EmployerLead? lead;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            lead = await connection.QuerySingleOrDefaultAsync<EmployerLead>(new CommandDefinition("""
                WITH leads AS MATERIALIZED (
                    SELECT siren, employer_name, given_name, family_name, website_origin,
                           ARRAY[planned_role, registry_organization_proof, registry_position_proof,
                                 legal_organization_observation_id] AS proofs
                    FROM knowledge.employer_affiliation_needed
                    WHERE request_key = @RequestKey AND legal_organization_observation_id IS NOT NULL
                )
                SELECT DISTINCT siren, employer_name AS EmployerName, given_name AS GivenName,
                       family_name AS FamilyName, website_origin AS WebsiteOrigin, inputs.fingerprint AS DocumentaryInput
                FROM leads CROSS JOIN (
                    SELECT sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint
                    FROM leads
                ) AS inputs
                """, new { claim.RequestKey }, cancellationToken: token));
        }

        if (lead is null)
            return new EnrichmentResult("lead-unavailable");

        var website = new Uri(lead.WebsiteOrigin, UriKind.Absolute);
        var search = await connector.ReadAsync(website, lead.Siren, lead.GivenName, lead.FamilyName, lead.EmployerName, token);
        if (search.Status == EmployerAffiliationSearchStatus.Incomplete)
            return new EnrichmentResult("incomplete-search", TimeSpan.FromDays(7));

        var evidence = search.Evidence;
        var snapshot = BuildSnapshot(claim.RequestKey, lead, evidence, clock.GetUtcNow());
        var stored = await snapshots.AcceptEmployerAffiliationAsync(snapshot, claim, lead.DocumentaryInput, token);
        return stored.Outcome switch
        {
            "accepted" or "unchanged" when evidence is not null => new EnrichmentResult("documented", TimeSpan.FromDays(30)),
            "accepted" or "unchanged" => new EnrichmentResult(
                search.Status == EmployerAffiliationSearchStatus.PublisherUnverified
                    ? "publisher-unverified" : "no-documentary-claim", TimeSpan.FromDays(60)),
            "superseded" => new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1)),
            _ => new EnrichmentResult(stored.Outcome)
        };
    }

    private ObservationSnapshot BuildSnapshot(string scope, EmployerLead lead, EmployerAffiliationEvidence? result,
        DateTimeOffset collectedAt)
    {
        var key = Kind + ":" + scope;
        if (result is null)
        {
            var uncheckedDocument = new ObservationDocument(key, MappingVersion, lead.EmployerName,
                "Vérification d’une affiliation professionnelle", lead.WebsiteOrigin, "Non spécifiée", collectedAt, null,
                Hash("no-documentary-claim"));
            return new ObservationSnapshot(Kind, uncheckedDocument, [], 0, 0, NoMinimumCoverage, PublicationScope: scope);
        }

        var profile = ToDocument(result.ProfileDocument);
        var publisher = ToDocument(result.PublisherDocument);
        var document = profile with { ExternalId = key, Sha256 = Hash(profile.Sha256 + publisher.Sha256) };
        var observedOn = DateOnly.FromDateTime(profile.CollectedAt.UtcDateTime);
        var organizationKey = key + ":organization";
        var personKey = key + ":person:profile";
        ObservationWithdrawalKey[] commonKeys =
        [
            new("document", profile.Url), new("document", publisher.Url), new("document", scope),
            new("observation", personKey)
        ];
        var organization = new ObservationEvidence(organizationKey, result.PublisherLocator, "declaration", observedOn,
            [], WithdrawalKeys: commonKeys, Document: publisher);
        var person = new ObservationEvidence(personKey, result.ProfileLocator, "declaration", observedOn,
            [], WithdrawalKeys: commonKeys, Document: profile);
        Observation[] observations =
        [
            new OrganizationObservation(organization, organizationKey, lead.EmployerName,
                "documented_organization", "unknown", null, [], ["siren:" + lead.Siren]),
            new PersonObservation(person, personKey, lead.GivenName, lead.FamilyName),
            new PositionObservation(person with { ExternalId = key + ":position" }, personKey, organizationKey,
                result.Role, "professional_affiliation", "observed_current", result.StartedOn,
                EffectiveFromPrecision: result.StartPrecision, EffectiveFromRaw: result.StartRaw,
                SourcePublishedOn: profile.PublishedOn)
        ];
        return new ObservationSnapshot(Kind, document, observations, observations.Length, 0, NoMinimumCoverage,
            PublicationScope: scope);
    }

    private static ObservationDocument ToDocument(SourceDocument source) =>
        new(source.ExternalId, MappingVersion, source.Producer, source.Title, source.Url,
            string.IsNullOrWhiteSpace(source.License) ? "Non spécifiée" : source.License,
            DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture),
            DateTimeOffset.TryParse(source.PublishedAt, CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var published) ? DateOnly.FromDateTime(published.Date) : null,
            source.Sha256);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record EmployerLead(string Siren, string EmployerName, string GivenName, string FamilyName,
        string WebsiteOrigin, byte[] DocumentaryInput);
}
