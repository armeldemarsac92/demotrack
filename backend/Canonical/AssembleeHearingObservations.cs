using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class AssembleeHearingObservations
{
    private const string MappingVersion = "rules:7";
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static ObservationSnapshot BuildSnapshot(AssembleeHearingReportRead result, string? analysisContract = null)
    {
        var (report, source, affiliations) = result;
        var document = ReadDocument(report, source, analysisContract);
        var publishedOn = document.PublishedOn;
        var observations = new List<Observation>();
        var people = new HashSet<string>(StringComparer.Ordinal);
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var affiliation in affiliations)
        {
            var organizationHash = Hash(ObservationNames.Normalize(affiliation.Organization));
            var nameHash = Hash(ObservationNames.Normalize(affiliation.RawName));
            var normalizedRole = ObservationNames.Normalize(affiliation.Role);
            var organizationKey = $"{report.Key}:organization:{organizationHash}";
            var personKey = $"{report.Key}:person:{organizationHash}:{nameHash}";
            var positionKey = $"{report.Key}:affiliation:{organizationHash}:{nameHash}:{Hash(normalizedRole)}";
            if (!positions.Add(positionKey))
                continue;

            var evidence = new ObservationEvidence(positionKey, affiliation.Locator, "official_record", publishedOn, [],
                SourceRecordId: report.Key, Document: document, WithdrawalKeys: [new("document", document.Url)]);
            if (people.Add(personKey))
            {
                // The report provides a single display name. Preserve it for normalized full-name matching.
                observations.Add(new PersonObservation(evidence with { ExternalId = personKey },
                    personKey, "", affiliation.RawName));
            }

            if (organizations.Add(organizationKey))
            {
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey },
                    organizationKey, affiliation.Organization, "documented_organization", "unknown", null, [], []));
            }

            observations.Add(new PositionObservation(evidence, personKey, organizationKey, affiliation.Role,
                ProfessionalAffiliation.PositionKind(normalizedRole), "unknown", affiliation.EffectiveFrom, affiliation.EffectiveTo,
                EffectiveFromPrecision: affiliation.EffectiveFrom is not null ? "day" : null,
                EffectiveToPrecision: affiliation.EffectiveTo is not null ? "day" : null, SourcePublishedOn: publishedOn,
                AffiliationIdentityRole: AffiliationIdentityRole.Mention,
                AffiliationOrganizationLabel: affiliation.Organization));
        }

        return new ObservationSnapshot(AssembleeHearingConnector.Source, document, observations, affiliations.Count, 0,
            NoMinimumCoverage, PublicationScope: report.Key,
            DocumentWithdrawalAliases: analysisContract is not null ? [document.Url] : null);
    }

    internal static ObservationDocument ReadDocument(AssembleeHearingReport report, SourceDocument source,
        string? analysisContract)
    {
        if (report.PublishedAt is not { } publishedAt)
            throw new InvalidDataException($"Le rapport {report.Key} n’indique aucune date de publication web.");

        var publishedOn = AssembleeHearingConnector.CivilDate(publishedAt);
        var metadata = Hash(publishedAt.ToString("O", CultureInfo.InvariantCulture) + "\n" + report.Title);
        return new ObservationDocument(report.Key, analysisContract ?? $"{MappingVersion}:{metadata}", source.Producer, report.Title, source.Url,
            source.License, DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture), publishedOn, source.Sha256);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
