namespace Demotrack.Ingestion;

internal sealed record BiographyOrganizationEvidence(SourceDocument Document, string Locator, string Nature,
    string? RecordUrl = null, string? ObservedOrganizationOn = null, string? VerifiedFactsJson = null);

internal sealed record BiographyOrganizationAttestation(string Siren, BiographyOrganizationEvidence[] Sources,
    string[]? DocumentaryDesignations = null);
