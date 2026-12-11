using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class GroupeSosNewsObservations
{
    private const string MappingVersion = "rules:2";
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static ObservationSnapshot BuildSnapshot(GroupeSosNewsArticle article)
    {
        var (source, roles) = article;
        var publishedOn = DateOnly.ParseExact(source.PublishedAt!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var scope = $"{GroupeSosNewsConnector.Source}:{source.ExternalId}";
        var document = new ObservationDocument(scope, MappingVersion, source.Producer, source.Title, source.Url,
            source.License, DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture), publishedOn, source.Sha256);
        var observations = new List<Observation>();
        var people = new HashSet<string>(StringComparer.Ordinal);
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<string>(StringComparer.Ordinal);
        ObservationWithdrawalKey[] withdrawalKeys = [new("document", document.Url)];

        foreach (var role in roles)
        {
            var organizationHash = Hash(ObservationNames.Normalize(role.Organization));
            var personHash = Hash(ObservationNames.Normalize(role.Name));
            var normalizedTitle = ObservationNames.Normalize(role.Title);
            var organizationKey = $"{scope}:organization:{organizationHash}";
            var personKey = $"{scope}:person:{organizationHash}:{personHash}";
            var positionKey = $"{scope}:affiliation:{organizationHash}:{personHash}:{Hash(normalizedTitle)}";
            if (!positions.Add(positionKey))
                continue;

            var evidence = new ObservationEvidence(positionKey, role.Locator, "declaration", publishedOn, [],
                SourceRecordId: scope, WithdrawalKeys: withdrawalKeys, Document: document);
            if (people.Add(personKey))
                observations.Add(new PersonObservation(evidence with { ExternalId = personKey }, personKey, "", role.Name));
            if (organizations.Add(organizationKey))
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey },
                    organizationKey, role.Organization, "documented_organization", "unknown", null, [], []));
            observations.Add(new PositionObservation(evidence, personKey, organizationKey, role.Title,
                ProfessionalAffiliation.PositionKind(normalizedTitle), "unknown", SourcePublishedOn: publishedOn,
                AffiliationIdentityRole: AffiliationIdentityRole.Mention, AffiliationOrganizationLabel: role.Organization));
        }

        return new ObservationSnapshot(GroupeSosNewsConnector.Source, document, observations, roles.Count, 0,
            NoMinimumCoverage, PublicationScope: scope, DocumentWithdrawalAliases: [document.Url], TrackDocumentCorrections: true);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
