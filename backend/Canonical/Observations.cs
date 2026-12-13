using System.Globalization;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal interface ISourceConnector
{
    string SourceKey { get; }
    Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken);
}

internal sealed record ObservationDocument(
    string ExternalId, string Version, string Producer, string Title, string Url, string License,
    DateTimeOffset CollectedAt, DateOnly? PublishedOn, string Sha256, DateTimeOffset? ProviderUpdatedAt = null);

internal sealed record ObservationSnapshot(
    string Source, ObservationDocument Document, IReadOnlyList<Observation> Observations,
    int Received, int Rejected, IReadOnlyDictionary<string, int> MinimumCoverage,
    DateOnly? CoverageStart = null, DateOnly? CoverageEnd = null,
    DateTime? EditionOrder = null, NominalArticleScope[]? ReplacedArticles = null, string? PublicationScope = null,
    long? ProviderRevision = null, RneEdition? RegistryEdition = null,
    IReadOnlyList<NominalTextScope>? ReplacedNominalTexts = null, string[]? DocumentWithdrawalAliases = null,
    bool TrackDocumentCorrections = false,
    IReadOnlyList<JorfRemovedNominalObject>? RemovedNominalObjects = null,
    Guid? JorfStockArticleBaseId = null, string[]? JorfStockArticlesRequiringHistoricalKeys = null)
{
    public const int ContractVersion = 1;
}
internal sealed record NominalArticleScope(string TextId, string ArticleId, DateOnly PublishedOn);
internal sealed record NominalTextScope(string TextId, DateOnly PublishedOn);

internal sealed record ObservationEvidence(
    string ExternalId, string Locator, string AssertionKind, DateOnly? ObservedOn,
    IReadOnlyList<string> References, bool IsPublic = true, string? SourceRecordId = null,
    ObservationWithdrawalKey[]? WithdrawalKeys = null, string? WithdrawalGroup = null,
    string? WithdrawalGroupMember = null, ObservationDocument? Document = null);

internal sealed record ObservationWithdrawalKey(string Scope, string Key, bool CarryForward = false);

internal abstract record Observation(ObservationEvidence Evidence);
internal sealed record PersonObservation(
    ObservationEvidence Evidence, string SourceEntityId, string GivenName, string FamilyName) : Observation(Evidence);
internal sealed record OrganizationObservation(
    ObservationEvidence Evidence, string SourceEntityId, string DisplayName, string OrganizationKind,
    string Sector, string? OriginalType, string[] FormerNames, string[] RegistryIdentifiers, bool? InvalidSiret = null,
    string? Acronym = null, string? UsageName = null)
    : Observation(Evidence);
internal enum AffiliationIdentityRole
{
    Reference,
    Mention
}

internal sealed record PositionObservation(
    ObservationEvidence Evidence, string PersonKey, string? OrganizationKey, string Title,
    string PositionKind, string TemporalStatus, DateOnly? EffectiveFrom = null, DateOnly? EffectiveTo = null,
    string? EffectiveFromPrecision = null, string? EffectiveToPrecision = null, string? EffectiveFromRaw = null,
    string? EffectiveToRaw = null, bool TemporalConflict = false, bool? DeclaredRetained = null,
    DateOnly? SourcePublishedOn = null, string? EmployerPersonKey = null, string? EmployerPositionKey = null,
    string? MunicipalityCode = null, string? MunicipalityCodeLocator = null,
    AffiliationIdentityRole? AffiliationIdentityRole = null, DateOnly? AffiliationHearingOn = null,
    string? AffiliationOrganizationLabel = null, string? PositionTypeLabel = null)
    : Observation(Evidence);
internal sealed record DeclarationObservation(
    ObservationEvidence Evidence, string PersonKey, string ProviderId, string ProviderVersion, string DeclarationKind,
    string? FiledValue = null, string? FiledPrecision = null) : Observation(Evidence);
internal sealed record InterestObservation(
    ObservationEvidence Evidence, string PersonKey, string DeclarationKey, string InterestKind, string IssuerName,
    decimal? CapitalPercentage = null, decimal? ShareCount = null, decimal? ValuationEuro = null) : Observation(Evidence);
internal sealed record RelationshipObservation(
    ObservationEvidence Evidence, string SubjectKey, string ObjectKey, string RelationshipType) : Observation(Evidence);
internal sealed record NominalDecisionObservation(
    ObservationEvidence Evidence, string PersonKey, string DecisionKind, string TextId, string ArticleId,
    string Title, string Excerpt, DateOnly PublishedOn, DateOnly? SignedOn, DateOnly? EffectiveOn,
    string? ContextLocator = null, string? ContextExcerpt = null, bool GovernmentActSilent = false,
    IReadOnlyList<string>? GovernmentActArticleIds = null, JorfCabinetIssuer? CabinetIssuer = null,
    string? ExtractedRoleTitle = null) : Observation(Evidence);
internal sealed record OfficialHolderAttestationObservation(
    ObservationEvidence Evidence, string TextId, string ArticleId, string PersonName, string AuthorityRole,
    DateOnly SignedOn, string ArticleExcerpt, string SignatureExcerpt, string SignatureLocator, string StructureLocator,
    IReadOnlyList<JorfAttributionSourceCitation> Citations) : Observation(Evidence);
internal sealed record LobbyingExerciseObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, DateOnly StartsOn, DateOnly EndsOn,
    DateTime? PublishedAt, string? PublicationValue, string? ExpenseBandEuro) : Observation(Evidence);
internal sealed record LobbyingActivityObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, string ActivityId, string Subject,
    string[] Domains, DateTime? PublishedAt, string? PublicationValue, LobbyingActionDetails[] Actions) : Observation(Evidence);
internal sealed record LobbyingActionDetails(
    string[] Types, string[] PublicOfficialCategories, string[] DecisionTypes, string Locator);
internal sealed record LobbyingClientObservation(
    ObservationEvidence Evidence, string OrganizationKey, string IdentifierType, string Identifier,
    string Name, bool? IsFormer) : Observation(Evidence);
internal sealed record EthicsOpinionObservation(
    ObservationEvidence Evidence, string Number, DateOnly OpinionOn, string Category, string? Outcome,
    string ReferenceUrl, string? NormalizedSubjectName = null, string? PublicationFormat = null) : Observation(Evidence);
internal sealed record RecusalObservation(
    ObservationEvidence Evidence, string ActNumber, string Role, DateOnly SignedOn, string ReferenceUrl,
    string? Scope = null, string? TransferTo = null, DateOnly? EffectiveOn = null, string? Excerpt = null)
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

internal static class ProfessionalAffiliation
{
    public static string PositionKind(string normalizedRole)
    {
        var title = $" {normalizedRole} ";
        return title.Contains(" affaires publiques ", StringComparison.Ordinal)
            || title.Contains(" relations institutionnelles ", StringComparison.Ordinal)
            ? "institutional_relations" : "professional_affiliation";
    }
}
