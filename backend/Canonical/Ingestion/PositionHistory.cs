namespace Demotrack.Canonical.Ingestion;

// The coverage of the incoming edition is validated independently by the
// snapshot store. Only a public roster can opt into historical admission.
internal static class PositionHistory
{
    // A reference carries its own dated evidence. Other items in that export
    // (for instance the directory hierarchy) need no historical republication.
    internal static bool TracksDirectoryEvidence(ObservationSnapshot input, string scope) =>
        scope.Length == 0 && !input.Overlapping && !input.ReviewOnly &&
        (input.Corrections.Length != 0 || input.Observations.OfType<PositionObservation>().Any(p => p.AffiliationReference && IsAttested(p)));

    private static bool IsAttested(PositionObservation position) =>
        position is
        {
            OrganizationKey: not null, EmployerPersonKey: null, TemporalConflict: false,
            Evidence: { IsPublic: true, AssertionKind: "official_record", Capture: null, ObservedOn: not null }
        }
        && (position is { AffiliationReference: true, TemporalStatus: "observed_current" }
            or { TemporalStatus: "ended", PositionKind: "administrative_assignment" });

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

    internal static void Validate(ObservationSnapshot input, string scope, bool streamed)
    {
        if (!input.RetainPositionHistory)
        {
            if (input.Corrections.Length != 0)
            {
                if (streamed || !TracksDirectoryEvidence(input, scope))
                    throw new InvalidDataException("La correction exige un annuaire à historique.");
                // A correction may end the assignment, so the successor need
                // not be a current reference. The old key must be absent in
                // every status, including ended and private observations.
                var positions = input.Observations.OfType<PositionObservation>().ToArray();
                PositionCorrections.Validate(input.Source, input.Document.Sha256, input.Corrections,
                    positions.Select(p => p.Evidence.ExternalId));
                var attested = positions.Where(IsAttested).Select(p => p.Evidence.ExternalId).ToHashSet(StringComparer.Ordinal);
                if (input.Corrections.Any(c => !attested.Contains(c.ReplacementKey)))
                    throw new InvalidDataException("Le remplacement doit être une fonction attestée dans cet annuaire.");
            }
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
        PositionCorrections.Validate(input.Source, input.Document.Sha256, input.Corrections,
            input.Observations.OfType<PositionObservation>().Select(p => p.Evidence.ExternalId));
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
