namespace Demotrack.Canonical.Ingestion;

// The coverage of the incoming edition is validated independently by the
// snapshot store. Only a public roster can opt into historical admission.
internal static class PositionHistory
{
    internal sealed class Episode
    {
        public long Id { get; init; }
        public required string Status { get; init; }
        public required string Person { get; init; }
        public required string Given { get; init; }
        public required string Family { get; init; }
        public long Holder { get; init; }
        public required string Office { get; init; }
        public long Organization { get; init; }
        public required string OrganizationKind { get; init; }
        public required string[] Identifiers { get; init; }
    }

    internal static ObservationSnapshot WithCorrections(ObservationSnapshot input, IConfiguration configuration)
    {
        var corrections = configuration.GetSection("Canonical:PositionCorrections").GetChildren()
            .Where(item => item["Source"] == input.Source && item["DocumentSha256"] == input.Document.Sha256)
            .Select(item => item.Get<PositionCorrection>() ?? throw new InvalidDataException("Rectificatif incomplet."));
        return input with { Corrections = [.. input.Corrections.Concat(corrections).Distinct()] };
    }

    internal static void Validate(ObservationSnapshot input, string scope, bool streamed)
    {
        if (!input.RetainPositionHistory)
        {
            if (input.Corrections.Length != 0)
                throw new InvalidDataException("La correction exige un annuaire à historique.");
            return;
        }

        if (scope.Length != 0 || streamed || input.Overlapping || input.ReviewOnly || input.Rejected != 0 ||
            input.RetainedCoverage is not null ||
            input.Observations.Any(o => o.Evidence is not { IsPublic: true, AssertionKind: "official_record", Capture: null }
                || o.Registration is not null || o is not (PersonObservation { NamedAct: null } or OrganizationObservation
                    or PositionObservation { OrganizationKey: not null, EmployerPersonKey: null, AffiliationReference: false })))
            throw new InvalidDataException("L’historique de fonctions exige un annuaire public complet et ses pièces officielles.");

        if (input.Corrections.Length == 0)
            return;
        var received = input.Observations.OfType<PositionObservation>().Select(p => p.Evidence.ExternalId).ToHashSet();
        var replaced = new HashSet<string>();
        foreach (var correction in input.Corrections)
        {
            if (correction.Source != input.Source || correction.DocumentSha256 != input.Document.Sha256 ||
                string.IsNullOrWhiteSpace(correction.Reference) || string.IsNullOrWhiteSpace(correction.ObsoleteKey) ||
                !received.Contains(correction.ReplacementKey) || received.Contains(correction.ObsoleteKey) ||
                !replaced.Add(correction.ObsoleteKey))
                throw new InvalidDataException("Le rectificatif doit identifier une fonction remplacée et son remplacement attesté.");
        }
    }

    internal static Dictionary<long, string?> Admit(ObservationSnapshot input, IEnumerable<Episode> previous)
    {
        var people = input.Observations.OfType<PersonObservation>().ToDictionary(p => p.SourceEntityId);
        var organizations = input.Observations.OfType<OrganizationObservation>().ToDictionary(o => o.SourceEntityId);
        var admitted = new Dictionary<long, string?>();
        var holders = new HashSet<string>();
        var offices = new HashSet<string>();
        foreach (var role in previous)
        {
            // A reassigned identifier is not evidence that the two holders
            // are the same person. Do not bind the old role to a new holder.
            if (people.TryGetValue(role.Person, out var person) &&
                (person.GivenName != role.Given || person.FamilyName != role.Family))
                continue;
            if (organizations.TryGetValue(role.Office, out var office) &&
                (office.OrganizationKind != role.OrganizationKind ||
                 !office.RegistryIdentifiers.ToHashSet(StringComparer.Ordinal).SetEquals(role.Identifiers)))
                continue;

            // Omission ends the assertion of current membership. Only the
            // original proof can supply dates and their precision.
            admitted.Add(role.Id, role.Status == "observed_current" ? "unknown" : role.Status);
            if (person is null && holders.Add(role.Person))
                admitted.TryAdd(role.Holder, null);
            if (office is null && offices.Add(role.Office))
                admitted.TryAdd(role.Organization, null);
        }
        return admitted;
    }
}
