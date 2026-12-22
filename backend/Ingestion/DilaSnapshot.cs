using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal sealed record SourceDocument(
    string Id, string Producer, string Dataset, string ExternalId, string Url, string Title,
    string CollectedAt, string? PublishedAt, string Filename, string License, string Sha256);

internal sealed record DilaSnapshot(
    SourceDocument Document, IReadOnlyList<DilaOrganization> Organizations,
    IReadOnlyList<DilaPosition> Positions, IReadOnlyList<DilaHierarchy> Hierarchy,
    int Received, int Rejected, int Duplicates, int ContradictoryIdentifiers);

internal sealed record DilaOrganization(
    string Id, string ExternalId, string Name, string? Type, string? Acronym,
    string? Mission, string? Website, string? Siren, string? Siret, bool InvalidSiret, string[] FormerNames, string? RecordUrl,
    string Locator, bool IsDirectory)
{
    internal OrganizationPresence? Presence { get; init; }
}

internal sealed record DilaPosition(
    string Id, string PersonId, string GivenName, string FamilyName, string Title,
    string OrganizationId, string Locator, string[] OfficialReferences);

internal sealed record DilaHierarchy(string ChildId, string ParentId, string Locator, bool IsDirectoryGrouping = false);

internal sealed record DilaAttachment(
    string OfficeKey, string? AlternateKey, string OfficeName, string? ParentKey, string? Institution,
    string Locator, DateOnly? UpdatedOn);
