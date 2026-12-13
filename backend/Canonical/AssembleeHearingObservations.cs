using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class AssembleeHearingObservations
{
    private const string MappingVersion = "rules:7";
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static ObservationSnapshot BuildSnapshot(AssembleeHearingReportRead result, string? analysisContract = null,
        IReadOnlyDictionary<string, string>? previousPositionKeys = null, AssembleeHearingRetirement[]? retirements = null)
    {
        var (report, source, affiliations) = result;
        var document = ReadDocument(report, source, analysisContract);
        var publishedOn = document.PublishedOn;
        var observations = new List<Observation>();
        var people = new HashSet<string>(StringComparer.Ordinal);
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<string>(StringComparer.Ordinal);
        var splitParents = (retirements ?? []).SelectMany(retirement => (retirement.Successors ?? [])
            .Select(successor => (successor, retirement.PreviousKey))).ToDictionary(
                split => split.successor, split => split.PreviousKey, StringComparer.Ordinal);
        foreach (var affiliation in affiliations)
        {
            var organizationHash = Hash(ObservationNames.Normalize(affiliation.Organization));
            var nameHash = Hash(ObservationNames.Normalize(affiliation.RawName));
            var normalizedRole = ObservationNames.Normalize(affiliation.Role);
            var organizationKey = $"{report.Key}:organization:{organizationHash}";
            var personKey = $"{report.Key}:person:{organizationHash}:{nameHash}";
            var positionKey = PositionKey(report.Key, organizationHash, nameHash, normalizedRole);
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

            var positionEvidence = previousPositionKeys?.TryGetValue(positionKey, out var previousKey) == true
                ? evidence with
                {
                    ExternalId = previousKey,
                    WithdrawalKeys = [.. evidence.WithdrawalKeys!, new("observation", positionKey, CarryForward: true)]
                }
                : splitParents.TryGetValue(positionKey, out var splitParent)
                    ? WithSplitParent(evidence, splitParent)
                    : evidence;
            observations.Add(new PositionObservation(positionEvidence, personKey, organizationKey, affiliation.Role,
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

    internal static ObservationEvidence WithSplitParent(ObservationEvidence evidence, string parentKey) =>
        evidence with { WithdrawalKeys = [.. (evidence.WithdrawalKeys ?? []), new("observation", parentKey, CarryForward: false)] };

    internal static IReadOnlyDictionary<string, string>? MatchCorrections(AssembleeHearingReportRead result,
        AssembleeHearingCorrection[] corrections)
    {
        if (corrections.Length == 0)
            return null;

        var proposed = ProposedPositions(result);
        var authorizedKeys = new HashSet<string>(StringComparer.Ordinal);
        var matches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var correction in corrections)
        {
            var previousName = ReadNameHash(result.Report.Key, correction.PreviousKey);
            var correctedName = ReadNameHash(result.Report.Key, correction.CorrectedKey);
            if (previousName is null || previousName != correctedName ||
                !authorizedKeys.Add(correction.PreviousKey) || !authorizedKeys.Add(correction.CorrectedKey) ||
                proposed.Contains(correction.PreviousKey) ||
                proposed[correction.CorrectedKey].Take(2).ToArray() is not [var corrected] ||
                PrimaryLocator(corrected.Locator) != correction.Locator)
                return null;

            matches.Add(correction.CorrectedKey, correction.PreviousKey);
        }
        return matches;
    }

    internal static bool MatchRetirements(AssembleeHearingReportRead result, AssembleeHearingRetirement[] retirements,
        IReadOnlyDictionary<string, string>? previousPositionKeys)
    {
        var proposed = ProposedPositions(result);
        var authorizedKeys = new HashSet<string>(previousPositionKeys?.Values ?? [], StringComparer.Ordinal);
        if (previousPositionKeys is not null)
            authorizedKeys.UnionWith(previousPositionKeys.Keys);
        foreach (var retirement in retirements)
        {
            var nameHash = ReadNameHash(result.Report.Key, retirement.PreviousKey);
            if (nameHash is null || string.IsNullOrWhiteSpace(retirement.Locator) ||
                PrimaryLocator(retirement.Locator) != retirement.Locator || proposed.Contains(retirement.PreviousKey) ||
                !authorizedKeys.Add(retirement.PreviousKey))
                return false;

            if (retirement.Successors is not { } successors)
                continue;
            if (successors.Length < 2)
                return false;
            foreach (var successor in successors)
                if (ReadNameHash(result.Report.Key, successor) != nameHash || !authorizedKeys.Add(successor) ||
                    proposed[successor].Take(2).ToArray() is not [var proposedSuccessor] ||
                    PrimaryLocator(proposedSuccessor.Locator) != retirement.Locator)
                    return false;
        }
        return retirements.Length > 0;
    }

    internal static IReadOnlySet<string> DuplicatePositionKeys(AssembleeHearingReportRead result) =>
        ProposedPositions(result).Where(position => position.Count() > 1).Select(position => position.Key).ToHashSet(StringComparer.Ordinal);

    private static ILookup<string, AssembleeHearingAffiliation> ProposedPositions(AssembleeHearingReportRead result) =>
        result.Affiliations.ToLookup(affiliation => PositionKey(result.Report.Key,
            Hash(ObservationNames.Normalize(affiliation.Organization)), Hash(ObservationNames.Normalize(affiliation.RawName)),
            ObservationNames.Normalize(affiliation.Role)), StringComparer.Ordinal);

    private static string? ReadNameHash(string reportKey, string key)
    {
        var prefix = $"{reportKey}:affiliation:";
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var hashes = key[prefix.Length..].Split(':');
        return hashes is [_, var name, _] && hashes.All(hash => hash.Length == 64 && hash.All(char.IsAsciiHexDigitLower))
            ? name : null;
    }

    internal static string PrimaryLocator(string locator) =>
        locator.Split([" / organisme ", " / note "], 2, StringSplitOptions.None)[0];

    private static string PositionKey(string reportKey, string organizationHash, string nameHash, string normalizedRole) =>
        $"{reportKey}:affiliation:{organizationHash}:{nameHash}:{Hash(normalizedRole)}";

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

internal sealed record AssembleeHearingCorrection(string PreviousKey, string CorrectedKey, string Locator);
internal sealed record AssembleeHearingRetirement(string PreviousKey, string Locator,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Successors = null);
