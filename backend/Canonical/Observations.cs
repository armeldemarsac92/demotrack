using System.Globalization;
using System.Text;

namespace Demotrack.Canonical;

internal sealed record ObservationDocument(
    string ExternalId, string Version, string Producer, string Title, string Url, string License,
    DateTimeOffset CollectedAt, DateOnly? PublishedOn, string Sha256, DateTimeOffset? ProviderUpdatedAt = null);

internal sealed record ObservationSnapshot(
    string Source, ObservationDocument Document, IReadOnlyList<Observation> Observations,
    int Received, int Rejected, IReadOnlyDictionary<string, int> MinimumCoverage)
{
    public const int ContractVersion = 1;
    public bool ReviewOnly { get; init; }
    public IReadOnlyDictionary<string, int>? RetainedCoverage { get; init; }
}

internal sealed record CapturedStatement(Ingestion.DocumentApproval Approval, string[] References,
    Ingestion.RawCitation[] Citations);

internal sealed record ObservationEvidence(
    string ExternalId, string Locator, string AssertionKind, DateOnly? ObservedOn,
    IReadOnlyList<string> References, bool IsPublic = true, string? SourceRecordId = null,
    CapturedStatement? Capture = null, string[]? WithdrawalAliases = null, string? WithdrawalGroup = null,
    string? WithdrawalMember = null, string[]? MemberAliases = null,
    string[]? DocumentAliases = null, string? CarryWithdrawal = null);

internal abstract record Observation(ObservationEvidence Evidence);

internal sealed record PersonObservation(
    ObservationEvidence Evidence, string SourceEntityId, string GivenName, string FamilyName,
    string? CoverageKind = null, string? IdentifierAuthority = null, string? ProfileUrl = null) : Observation(Evidence);

internal sealed record DeclarationObservation(
    ObservationEvidence Evidence, string PersonKey, string ProviderId, string ProviderVersion, string DeclarationKind,
    string? FiledValue, string? FiledPrecision) : Observation(Evidence);

internal sealed record InterestObservation(
    ObservationEvidence Evidence, string PersonKey, string IssuerName, decimal? CapitalPercentage,
    decimal? ShareCount, decimal? ValuationEuro) : Observation(Evidence);

// Set only by a mapping that has verified the legal unit and the issuing register.
internal enum SirenEvidence { Register, Attestation }

internal sealed record OrganizationObservation(
    ObservationEvidence Evidence, string SourceEntityId, string DisplayName, string OrganizationKind,
    string Sector, string? OriginalType, string[] FormerNames, string[] RegistryIdentifiers, bool? InvalidSiret = null,
    SirenEvidence? SirenEvidence = null, string? Acronym = null, string? Mission = null, string? Website = null,
    string? UsageName = null, string[]? LobbyingSectors = null, string[]? LobbyingCategories = null, string[]? LobbyingLocators = null)
    : Observation(Evidence);

internal sealed record LobbyingExerciseObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, DateOnly StartsOn, DateOnly EndsOn,
    DateTime? PublishedAt, string? PublicationValue, string? ExpenseBandEuro) : Observation(Evidence);

internal sealed record LobbyingActivityObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, string ActivityId, string Subject,
    string[] Domains, DateTime? PublishedAt, string? PublicationValue, LobbyingActionDetails[] Actions) : Observation(Evidence);

internal sealed record LobbyingActionDetails(
    string[] Types, string[] PublicOfficialCategories, string[] DecisionTypes, string[] Beneficiaries, string Locator);

internal sealed record LobbyingClientObservation(
    ObservationEvidence Evidence, string OrganizationKey, string IdentifierType, string Identifier,
    string Name, bool? IsFormer, DateTime? AddedAt, DateTime? DeactivatedAt, DateOnly? CeasedOn) : Observation(Evidence);

internal sealed record RelationshipObservation(
    ObservationEvidence Evidence, string SubjectKey, string ObjectKey, string RelationshipType) : Observation(Evidence);

// Only an independently verified, day-precise mandate carries these matching keys.
internal enum MandateBasis { Appointment, Register, Exercise }

internal sealed record MandateEvidence(MandateBasis Basis, string Role, string[] Authorities);

internal sealed record PositionObservation(
    ObservationEvidence Evidence, string PersonKey, string? OrganizationKey, string Title,
    string PositionKind, string TemporalStatus, DateOnly? EffectiveFrom = null, DateOnly? EffectiveTo = null,
    MandateEvidence? Mandate = null, string? EffectiveFromPrecision = null, string? EffectiveToPrecision = null,
    bool AffiliationReference = false, DateOnly? SourcePublishedOn = null,
    string? EmployerPersonKey = null, string? EmployerPositionKey = null,
    bool TemporalConflict = false, DateOnly? ElectedAt = null, string? SourceStatus = null,
    string? EffectiveFromRaw = null, string? EffectiveToRaw = null, bool? DeclaredRetained = null,
    string? MunicipalityCode = null, string? MunicipalityCodeLocator = null)
    : Observation(Evidence);

internal static class ObservationNames
{
    public static string Normalize(string original)
    {
        var result = new StringBuilder(original.Length);
        var separator = false;
        foreach (var rune in original.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (!Rune.IsLetterOrDigit(rune))
            {
                separator = result.Length > 0;
                continue;
            }

            if (separator)
            {
                result.Append(' ');
                separator = false;
            }

            result.Append(rune.Value switch
            {
                'Œ' or 'œ' => "oe",
                'Æ' or 'æ' => "ae",
                _ => Rune.ToLowerInvariant(rune).ToString()
            });
        }

        return result.ToString();
    }
}
