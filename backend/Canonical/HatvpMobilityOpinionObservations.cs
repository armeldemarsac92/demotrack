using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class HatvpMobilityOpinionObservations(HatvpMobilityOpinionConnector connector)
{
    public const string Source = HatvpMobilityOpinionConnector.Source;
    internal const int MappingVersion = 39;
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static bool IsCandidate(EthicsOpinionObservation opinion) =>
        (opinion.Category is "Reconversion professionnelle (agent)" or "Reconversion professionnelle (resp.)" or
            "Création / reprise d'entreprise") && OpinionReference(opinion) is not null;

    public async Task<ObservationSnapshot> ReadAsync(EthicsOpinionObservation opinion, CancellationToken token)
    {
        if (!IsCandidate(opinion) || OpinionReference(opinion) is not { } url)
            throw new InvalidDataException("La référence ne correspond pas à un avis public de mobilité du catalogue HATVP.");

        var result = await connector.ReadAsync(url, opinion.Number, opinion.OpinionOn, token);
        return BuildSnapshot(opinion, result);
    }

    internal static ObservationSnapshot BuildSnapshot(EthicsOpinionObservation opinion, HatvpMobilityOpinion result)
    {
        var scope = opinion.Evidence.ExternalId;
        var documentKey = $"{Source}:{scope}";
        var catalogue = opinion.Evidence.Document!;
        var version = result.IsAvailable
            ? FormattableString.Invariant($"rules:{MappingVersion}:{opinion.OpinionOn:yyyy-MM-dd}")
            : "unavailable";
        var document = new ObservationDocument(documentKey, version, catalogue.Producer,
            $"Avis de mobilité HATVP n° {opinion.Number}", opinion.ReferenceUrl, catalogue.License,
            result.CollectedAt, PublishedOn: null, result.Sha256);
        var observations = new List<Observation>();
        if (result.Subject is { } subject)
        {
            var personKey = documentKey + ":subject";
            var documentKeys = new ObservationWithdrawalKey[]
            {
                new("document", opinion.ReferenceUrl), new("document", documentKey), new("document", scope),
                new("observation", scope)
            };
            ObservationWithdrawalKey[] officeKeys = [..documentKeys, new("observation", personKey)];
            var subjectLocator = subject.PriorOpinionReferences.Length == 0 ? "Page 1, titre et paragraphe 1"
                : "Page 1, titre, visas et paragraphe 1";
            observations.Add(new PersonObservation(new ObservationEvidence(personKey, subjectLocator,
                "official_record", opinion.OpinionOn, subject.PriorOpinionReferences, WithdrawalKeys: documentKeys), personKey,
                subject.GivenName, subject.FamilyName));

            var organizations = new HashSet<string>(StringComparer.Ordinal);
            var positions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var office in subject.Offices)
            {
                var organizationKey = OfficeOrganizationKey(documentKey, office);
                if (organizations.Add(organizationKey))
                {
                    observations.Add(new OrganizationObservation(new ObservationEvidence(organizationKey, office.Locator,
                        "official_record", opinion.OpinionOn, [], WithdrawalKeys: officeKeys),
                        organizationKey, office.Organization, "documented_organization", "public",
                        office.Kind == "ministerial_cabinet" ? "cabinet ministériel" : null, [], []));
                }

                var positionKey = OfficeKey(documentKey, office);
                if (positions.Add(positionKey))
                {
                    ObservationWithdrawalKey[] withdrawalKeys = office.SupersededComposite is { } composite
                        ? [..officeKeys, new("observation", LegacyOfficeKey(documentKey, office)),
                            new("observation", OfficeKey(documentKey, composite)),
                            new("observation", LegacyOfficeKey(documentKey, composite)),
                            new("observation", OfficeOrganizationKey(documentKey, composite))]
                        : [..officeKeys, new("observation", LegacyOfficeKey(documentKey, office))];
                    var evidence = new ObservationEvidence(positionKey, office.Locator, "official_record", opinion.OpinionOn,
                        office.References, WithdrawalKeys: withdrawalKeys);
                    observations.Add(new PositionObservation(evidence, personKey, organizationKey, office.Title,
                        office.Kind, "ended", office.StartsOn?.Value, office.EndsOn?.Value, office.StartsOn?.Precision,
                        office.EndsOn?.Precision, office.StartsOn?.Raw, office.EndsOn?.Raw));
                }
            }

            if (subject.Employment is { } employment)
            {
                var organizationHash = Hash(ObservationNames.Normalize(employment.Organization));
                var organizationKey = $"{documentKey}:employment-organization:{organizationHash}";
                var positionKey = $"{documentKey}:employment:{organizationHash}:" +
                    Hash($"{ObservationNames.Normalize(employment.Title)}|{DateKey(employment.StartsOn)}");
                var evidence = new ObservationEvidence(positionKey, employment.Locator, "official_record", opinion.OpinionOn,
                    [], WithdrawalKeys: officeKeys);
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey },
                    organizationKey, employment.Organization, "documented_organization", "unknown", employment.OrganizationType, [], [],
                    Acronym: employment.OrganizationAcronym));
                observations.Add(new PositionObservation(evidence, personKey, organizationKey, employment.Title,
                    "professional_affiliation", "observed_current", employment.StartsOn?.Value,
                    EffectiveFromPrecision: employment.StartsOn?.Precision, EffectiveFromRaw: employment.StartsOn?.Raw));
            }

            if (subject.PlannedMove is { } move)
            {
                var organizationHash = Hash(ObservationNames.Normalize(move.FormerOrganizationLabel ?? move.Organization));
                var organizationKey = $"{documentKey}:planned-organization:{organizationHash}";
                var positionKey = $"{documentKey}:planned-position:{organizationHash}:{Hash(ObservationNames.Normalize(move.Title))}";
                var evidence = new ObservationEvidence(positionKey, move.Locator, "assertion", opinion.OpinionOn,
                    [], IsPublic: false, WithdrawalKeys: officeKeys);
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey },
                    organizationKey, move.Organization, "documented_organization", "private", move.OrganizationType, [], [],
                    Acronym: move.OrganizationAcronym));
                observations.Add(new PositionObservation(evidence, personKey, organizationKey, move.Title,
                    "professional_affiliation", "planned"));
            }

            if (subject.Branch is { } branch)
            {
                var nameHash = Hash(ObservationNames.Normalize(branch.Name));
                var parentHash = Hash(ObservationNames.Normalize(branch.ParentName));
                var branchKey = $"{documentKey}:documented-branch:{nameHash}";
                var parentKey = $"{documentKey}:documented-parent:{parentHash}";
                var relationshipKey = $"{documentKey}:branch-part-of:{nameHash}:{parentHash}";
                var evidence = new ObservationEvidence(relationshipKey, branch.Locator, "official_record",
                    opinion.OpinionOn, [], SourceRecordId: scope, WithdrawalKeys: documentKeys);
                observations.Add(new OrganizationObservation(evidence with { ExternalId = branchKey },
                    branchKey, $"{branch.Name} ({branch.Acronym})", "documented_organization", "private", "branche", [], []));
                observations.Add(new OrganizationObservation(evidence with { ExternalId = parentKey },
                    parentKey, branch.ParentName, "documented_organization", "private", "association", [], []));
                observations.Add(new RelationshipObservation(evidence with
                {
                    WithdrawalKeys = [..documentKeys, new("observation", branchKey), new("observation", parentKey)]
                }, branchKey, parentKey, "PART_OF"));
            }
        }

        return new ObservationSnapshot(Source, document, observations, observations.Count, 0, NoMinimumCoverage,
            PublicationScope: scope);
    }

    private static string OfficeOrganizationKey(string documentKey, HatvpFormerOffice office) =>
        $"{documentKey}:organization:{Hash(ObservationNames.Normalize(office.Organization))}";

    private static string OfficeKey(string documentKey, HatvpFormerOffice office) =>
        $"{documentKey}:office:{Hash($"{ObservationNames.Normalize(office.Title)}|{DateKey(office.StartsOn)}|{DateKey(office.EndsOn)}")}";

    private static string LegacyOfficeKey(string documentKey, HatvpFormerOffice office)
    {
        var title = office.HadCommaBeforePeriod ? office.Title + "," : office.Title;
        return $"{documentKey}:office:{Hash($"{title}|{office.StartsOn?.Raw}|{office.EndsOn?.Raw}")}";
    }

    private static string? DateKey(HatvpOfficeDate? date) => date is null
        ? null
        : $"{date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{date.Precision}";

    private static Uri? OpinionReference(EthicsOpinionObservation opinion)
    {
        var evidence = opinion.Evidence;
        if (!evidence.IsPublic || evidence.Document?.Url != EthicsConnector.CatalogueUrl ||
            !evidence.References.Contains(opinion.ReferenceUrl, StringComparer.Ordinal) ||
            !Uri.TryCreate(opinion.ReferenceUrl, UriKind.Absolute, out var url) ||
            !HatvpMobilityOpinionConnector.IsOfficialPdf(url) ||
            evidence.ExternalId != $"{EthicsConnector.Source}:{opinion.Number}:{Hash(url.AbsoluteUri)}")
            return null;
        return url;
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
