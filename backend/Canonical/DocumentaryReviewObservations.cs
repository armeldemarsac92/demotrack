using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal abstract record DocumentaryReviewObservation(ObservationEvidence Evidence) : Observation(Evidence);

internal sealed record WikidataClaimObservation(
    ObservationEvidence Evidence, string Qid, string Property, string ValueQid, string Rank,
    string BiographyId, string BiographyUrl, IReadOnlyList<WikidataDate> StartsAt,
    IReadOnlyList<WikidataDate> EndsAt, IReadOnlyList<string> Degrees, IReadOnlyList<WikidataReference> ClaimReferences)
    : DocumentaryReviewObservation(Evidence);

internal sealed record AdministrativeDocumentObservation(
    ObservationEvidence Evidence, string Origin, string DocumentKind, string? CommunicatedAt, string? UpdatedAt,
    string? PublishedAt = null)
    : DocumentaryReviewObservation(Evidence);

internal sealed record AdministrativeAssertionObservation(
    ObservationEvidence Evidence, string Role, string Organization, string? GivenName, string? FamilyName,
    string? SourcePersonReference, string? Scope, string? StartsAt, string? EndsAt) : DocumentaryReviewObservation(Evidence);

internal sealed record RegistryUnitObservation(
    ObservationEvidence Evidence, string Siren, string Denomination, string? LegalForm, string? Acronym,
    DateOnly? CreationDate, DateOnly? DissolutionDate) : DocumentaryReviewObservation(Evidence);

internal sealed record RegistryMandateObservation(
    ObservationEvidence Evidence, string RegisteredSiren, string HolderSiren, string RoleCode, DateOnly? EffectiveDate)
    : DocumentaryReviewObservation(Evidence);
