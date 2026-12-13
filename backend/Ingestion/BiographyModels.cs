using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal sealed record BiographyCollection(IReadOnlyList<BiographyProfile> Profiles, int Received, string? IndexSha256 = null);

internal sealed record BiographyProfile(string Id, string GivenName, string FamilyName, SourceDocument Document,
    string? UpdatedAt, IReadOnlyList<BiographyPosition> Positions)
{
    public BiographyPosition? PlannedPosition { get; init; }
    public string? EvidenceSha256 { get; init; }
    public string IdentityLocator { get; init; } = "Titre de la notice";
}

internal sealed record BiographyPosition(string Id, string OrganizationId, string OrganizationName, string OrganizationType,
    string Title, string Sector, string? StartsAt, string? EndsAt, string Locator)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Excerpt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupId { get; init; }

    [JsonIgnore]
    public string? OrganizationDesignation { get; init; }

    [JsonIgnore]
    public string? OrganizationAcronym { get; init; }

    [JsonIgnore]
    public string? OrganizationAcronymLocator { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OrganizationLocator { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BiographyOrganizationAttestation? OrganizationAttestation { get; init; }

    public string? StartPrecision => Precision(StartsAt);
    public string? EndPrecision => Precision(EndsAt);

    private static string? Precision(string? date) => date?.Length switch
    {
        4 => "year",
        7 => "month",
        10 => "day",
        _ => null
    };
}
