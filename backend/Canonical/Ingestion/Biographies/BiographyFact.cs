using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record BiographyFact
{
    public string PersonKey { get; init; } = "";
    public string OrganizationKey { get; init; } = "";
    public string RoleKey { get; init; } = "";
    public string GivenName { get; init; } = "";
    public string FamilyName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Organization { get; init; } = "";
    public string Sector { get; init; } = "unknown";
    public string? OrganizationType { get; init; }
    public string Kind { get; init; } = "documented_position";
    public string? Start { get; init; }
    public string? End { get; init; }
    public string? Observed { get; init; }
    public string? Published { get; init; }
    public string Locator { get; init; } = "";
    public string PersonLocator { get; init; } = "";
    public string OrganizationLocator { get; init; } = "";
    public string Url { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long DocumentId { get; init; }
    public string[] DocumentAliases { get; init; } = [];
    public long? OrganizationDocumentId { get; init; }
    public string[] OrganizationDocumentAliases { get; init; } = [];
    public string[] RoleAliases { get; init; } = [];
    public string[] PersonAliases { get; init; } = [];
    public string[] OrganizationAliases { get; init; } = [];
    public CapturedStatement? Capture { get; init; }
    public Guid? BatchId { get; init; }
    public bool WasPublic { get; init; }
    public string? PriorTemporalStatus { get; init; }
    public string? PriorAttestationDigest { get; init; }
    public long? PriorObservationId { get; init; }
    public long? OriginId { get; init; }
    public BiographyOrganizationAttestation? Attestation { get; init; }
    public Guid? ReadingAttempt { get; init; }
    public Guid? ReviewAttempt { get; init; }
    public int[] ApprovedPassages { get; init; } = [];

    internal bool SameFunction(BiographyFact other) => ObservationNames.Normalize(Title) == ObservationNames.Normalize(other.Title) &&
        ObservationNames.Normalize(Organization) == ObservationNames.Normalize(other.Organization);
}

internal static class BiographyValues
{
    internal static string NoticePersonKey(string id) => "biographies:person:" + id;

    internal static string NoticeDocumentKey(string source, string id, SourceDocument document) =>
        source + ":" + Digest(new { id, document.Sha256, document.Url });

    internal static string Digest<T>(T value) => DocumentExtraction.Digest(JsonSerializer.Serialize(value));
    internal static DateOnly ParisDay(DateTimeOffset date) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(date,
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")).DateTime);
    internal static DateOnly? Day(string? date) => date is null ? null : DateOnly.ParseExact(date, ["yyyy", "yyyy-MM", "yyyy-MM-dd"], CultureInfo.InvariantCulture);
    internal static string? Precision(string? date) => date?.Length switch { 4 => "year", 7 => "month", 10 => "day", _ => null };
}
