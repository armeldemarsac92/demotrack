using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class OfficialAppointments
{
    // Bump when changing which pieces are read or how. Older editions are
    // normalized from their persisted observations, without a new import.
    internal const int Version = 3;

    internal static IReadOnlyList<AssignmentProof> Directory(IEnumerable<Observation> rows)
    {
        var people = rows.OfType<PersonObservation>().ToDictionary(p => p.SourceEntityId);
        var offices = rows.OfType<OrganizationObservation>().ToDictionary(o => o.SourceEntityId);
        var proofs = new List<AssignmentProof>();
        foreach (var role in rows.OfType<PositionObservation>())
        {
            if (role.OrganizationKey is null || role.Evidence.References.Count == 0)
                continue;
            var person = people[role.PersonKey];
            if (Assignment(role.Evidence.ExternalId, $"{person.GivenName} {person.FamilyName}",
                role.Title, offices[role.OrganizationKey].DisplayName, role.Evidence.References) is { } proof)
                proofs.Add(proof);
        }
        return proofs;
    }

    internal static AssignmentProof? Assignment(string id, string name, string title, string office, IEnumerable<string> links)
    {
        if (JorfAppointmentEvidence.Assignment(title, office) is not { } role)
            return null;

        var references = links.Select(OfficialActReference.Read).OfType<string>().Distinct().ToArray();
        return references.Length == 0 ? null : new(id, Version, Office(name, role), references);
    }

    internal static AssignmentProof? Measure(string id, string name, string kind, string excerpt,
        string text, string article, DateOnly? effective)
    {
        if (!OfficialActReference.ValidIds(text, article) ||
            JorfAppointmentEvidence.Measure(excerpt, name, kind) is not { } clause ||
            clause.EffectiveDate != effective)
            return null;

        return new(id, Version, Office(name, clause.Role), [text + "#" + article, article, text],
            clause.Institution is null ? null : ObservationNames.Normalize(clause.Institution),
            "https://www.legifrance.gouv.fr/jorf/article_jo/" + article);
    }

    private static string Office(string name, string role) => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { JorfAppointmentEvidence.Holder(name), role })));
}
