namespace Demotrack.Ingestion;

internal sealed record ParliamentaryMandates(
    SourceDocument Document, IReadOnlyList<ParliamentaryActor> Actors,
    IReadOnlyList<ParliamentaryBody> Bodies, IReadOnlyList<ParliamentaryMandate> Mandates,
    int Received, int Excluded, int Rejected, string? ExportLastModified = null);

internal sealed record ParliamentaryActor(string ExternalId, string Name, string Locator,
    string? DeclaredProfession = null, string? ProfessionLocator = null);

internal sealed record ParliamentaryBody(string ExternalId, string Name, string Type, string Locator);

internal sealed record ParliamentaryMandate(
    string ExternalId, string ActorId, string BodyId, string Title, DateOnly? StartsAt, DateOnly? EndsAt,
    DateOnly? PublishedAt, DateOnly? ElectedAt, string? SourceStatus, string Locator);
