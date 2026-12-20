using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal sealed record BiographyOrganizationEvidence(SourceDocument Document, string Locator, string Nature,
    string? RecordUrl = null, string? ObservedOrganizationOn = null, string? VerifiedFactsJson = null)
{
    // The historical graph and manifest digest retain their existing representation.
    [JsonIgnore]
    public OrganizationSupport? Support { get; init; }
}

[Flags]
internal enum OrganizationSupportKind
{
    Identifier = 1,
    EpisodeOrganization = 2
}

internal sealed record OrganizationSupport(string Source, OrganizationSupportKind Kind, string? AssertedSiren = null)
{
    public string[] WithdrawalSources { get; init; } = [];
    public bool RecordWideWithdrawal { get; init; }
    public OrganizationSupportReading? Reading { get; init; }
}

internal sealed record OrganizationSupportReading(long DocumentId, Guid? AttemptId, string? InputSha256, string? FactsSha256,
    Guid? ReviewAttemptId = null, string? ReviewFactsSha256 = null);

internal sealed record BiographyOrganizationAttestation(string Siren, BiographyOrganizationEvidence[] Sources,
    string[]? DocumentaryDesignations = null)
{
    private const OrganizationSupportKind Required = OrganizationSupportKind.Identifier | OrganizationSupportKind.EpisodeOrganization;

    public bool IsEligible() => EntrepriseConnector.IsSiren(Siren) && Sources.Length >= 2 &&
        Sources.All(ValidSupport) && Sources.Select(p => p.Document.Id).Distinct().Count() == Sources.Length &&
        Sources.Select(p => (p.Support!.Source, p.Document.ExternalId)).Distinct().Count() == Sources.Length &&
        Sources.Select(p => p.Document.Sha256).Distinct().Count() == Sources.Length &&
        Sources.Select(p => p.Document.Url).Distinct().Count() == Sources.Length &&
        Sources.Aggregate((OrganizationSupportKind)0, (kind, proof) => kind | proof.Support!.Kind) == Required;

    private bool ValidSupport(BiographyOrganizationEvidence proof) =>
        proof.Support is { } support && support.Kind != 0 && (support.Kind & Required) == support.Kind &&
        (support.Kind.HasFlag(OrganizationSupportKind.Identifier) ? support.AssertedSiren == Siren : support.AssertedSiren is null) &&
        !string.IsNullOrWhiteSpace(support.Source) && support.WithdrawalSources.All(s => !string.IsNullOrWhiteSpace(s)) &&
        !string.IsNullOrWhiteSpace(proof.Document.ExternalId) && ValidDigest(proof.Document.Sha256) &&
        Uri.TryCreate(proof.Document.Url, UriKind.Absolute, out var url) && url.Scheme == "https" &&
        !string.IsNullOrWhiteSpace(proof.Locator) &&
        (support.Reading is null || support.Reading is { DocumentId: > 0, AttemptId: not null } reading &&
            ValidDigest(reading.InputSha256) && ValidDigest(reading.FactsSha256) &&
            reading.ReviewAttemptId is { } review && review != reading.AttemptId && ValidDigest(reading.ReviewFactsSha256));

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } &&
        digest.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
