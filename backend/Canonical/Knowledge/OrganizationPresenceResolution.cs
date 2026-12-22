namespace Demotrack.Canonical.Knowledge;

// Independent organization-level facts can corroborate an unnumbered record.
// A shared host is also evidence against uniqueness, including its services.
internal static class OrganizationPresenceResolution
{
    internal static IdentityDecision[] Resolve(Entry[] entries, IdentityDirections registrations)
    {
        var proposals = entries.GroupBy(item => item.Site)
            .SelectMany(site => Compare(site, registrations))
            .GroupBy(d => (d.ClaimObservationId, d.DecisionObservationId))
            .Select(group => group.OrderByDescending(d => d.State == "confirmed")
                .ThenBy(d => d.ReferenceId, StringComparer.Ordinal).First())
            .ToArray();

        // A body can list several websites. Do not chain matches through it.
        var directions = new IdentityDirections(proposals.Where(d => d.State == "confirmed")
            .Select(d => (d.ClaimantId, d.SubjectId)).ToHashSet());
        return proposals.Select(d => directions.Conflicts(d.ClaimantId, d.SubjectId)
            ? d with { State = "ambiguous" } : d).ToArray();
    }

    private static IEnumerable<IdentityDecision> Compare(IGrouping<string, Entry> site, IdentityDirections registrations)
    {
        var dedicated = site.Count() == 2;
        foreach (var names in site.Where(row => row.Whole && row.Name.Length > 0).GroupBy(row => row.Name))
        {
            // Require one identifiable pair. Registry claims never pass through
            // this method to bypass an ambiguous or contested registration.
            if (names.ToArray() is not [var a, var b] || a.Id == b.Id || a.Numbered && b.Numbered ||
                a.DocumentSha256 == b.DocumentSha256 || a.Url == b.Url ||
                !AttestationOrigin.Independent([a.Origin, b.Origin]))
                continue;

            if (b.Numbered || !a.Numbered && b.Id.CompareTo(a.Id) < 0)
                (a, b) = (b, a);
            var confirmed = dedicated && a.Homepage is not null && a.Homepage == b.Homepage &&
                a.Fingerprint is not null && a.Fingerprint == b.Fingerprint &&
                !registrations.Conflicts(a.Id, b.Id);
            yield return new IdentityDecision(a.Id, b.Id, a.Observation, b.Observation,
                site.Key, confirmed ? "confirmed" : "ambiguous");
        }
    }

    internal sealed record Entry(Guid Id, long Observation, string Site, string Name, string? Homepage,
        string? Fingerprint, string Extent, Array Identifiers, bool? InvalidSiret, string Source, long Revision,
        string ExternalId, string DocumentSha256, string Url)
    {
        internal AttestationOrigin? Origin { get; init; }
        internal bool Numbered => Identifiers.Length > 0;
        internal bool Whole => Extent == nameof(OrganizationExtent.Whole) && InvalidSiret != true &&
            Identifiers is string[] ids && ids.All(id => !string.IsNullOrEmpty(id) && !id.StartsWith("siret:", StringComparison.Ordinal)) &&
            !string.IsNullOrWhiteSpace(Url) && Revision > 0 && ObservationReference.CanEncode(Source, ExternalId);
    }
}
