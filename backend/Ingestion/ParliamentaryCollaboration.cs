namespace Demotrack.Ingestion;

internal sealed record ParliamentaryCollaboration(
    string ActorId, string MandateId, string BodyId, string GivenName, string FamilyName,
    DateOnly? StartsAt, DateOnly? EndsAt, string Locator);
