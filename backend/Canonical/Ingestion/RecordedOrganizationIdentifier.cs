namespace Demotrack.Canonical.Ingestion;

internal sealed record RecordedOrganizationIdentifier
{
    public required long ObservationId { get; init; }
    public required string OrganizationKind { get; init; }
    public required string AssertionKind { get; init; }
    public required string?[] RegistryIdentifiers { get; init; }
    public required bool RegistryAuthority { get; init; }
    public required bool? InvalidSiret { get; init; }
    public required string? Evidence { get; init; }
    public required string Scope { get; init; }
    public required string? RegisterSiren { get; init; }
    public required string? RegisterOutcome { get; init; }
    public required string Source { get; init; }
    public required string Entity { get; init; }
    public required string ExternalId { get; init; }
    public required string SourceRecordId { get; init; }
    public required string Locator { get; init; }
    public required string Url { get; init; }
    public required string DocumentKey { get; init; }
    public required string DocumentVersion { get; init; }

    internal string? Siren => RegistryIdentifiers.FirstOrDefault(reference =>
        reference?.StartsWith("siren:", StringComparison.Ordinal) == true)?[6..];
}

internal sealed record RecoveredOrganizationIdentifier(AttestationOrigin Origin, SirenEvidence? Evidence = null);
