using Demotrack.Ingestion;

namespace Demotrack.Canonical.Knowledge;

internal sealed record DeclaredActivity(long ObservationId, Guid PersonId, Guid OrganizationId, bool Requested,
    string Source, string ExternalId, string Title, string Kind, string Status, string Employer, string Sector, DateOnly Start, DateOnly End,
    string? StartPrecision, string? EndPrecision, bool? Retained, bool Placeholder, bool Conflict,
    bool? InvalidSiret, Array Identifiers, string Digest, string Locator, string? Filing, string? Version,
    string? FilingLocator)
{
    private DateOnly LastPossibleEnd => EndPrecision switch
    {
        "year" => new(End.Year, 12, 31),
        "month" => new(End.Year, End.Month, DateTime.DaysInMonth(End.Year, End.Month)),
        _ => End
    };

    internal bool Complete =>
        !Placeholder && !Conflict && InvalidSiret != true && Start <= LastPossibleEnd &&
        !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Employer) &&
        StartPrecision is "year" or "month" or "day" && EndPrecision is "year" or "month" or "day" &&
        !string.IsNullOrWhiteSpace(Filing) && !string.IsNullOrWhiteSpace(Version) &&
        !string.IsNullOrWhiteSpace(FilingLocator) && Locator.StartsWith(FilingLocator + "/", StringComparison.Ordinal);
}

internal sealed record PositionParticipants(Guid Holder, Guid Organization, Guid? Employer, Guid? LegalUnit, string? Siren);

internal static class DeclaredCareerEpisodes
{
    private sealed record ActivityKey(string Title, string Kind, string Status, string Sector,
        DateOnly Start, DateOnly End, string? StartPrecision, string? EndPrecision);

    private static ActivityKey Key(DeclaredActivity role) => new(role.Title, role.Kind, role.Status, role.Sector,
        role.Start, role.End, role.StartPrecision, role.EndPrecision);

    // Cheap candidate selection only. Neither a name nor an uncontradicted
    // identifier proves that two employers are the same.
    public static DeclaredActivity[] Candidates(IEnumerable<DeclaredActivity> roles) =>
        roles.GroupBy(Key).Where(group => group.Any(r => r.Requested) && group.Count() > 1)
            .SelectMany(group => group).ToArray();

    public static IEnumerable<EpisodePair> Match(DeclaredActivity[] candidates,
        Dictionary<long, PositionParticipants> participants)
    {
        var groups = candidates.Where(r => participants.ContainsKey(r.ObservationId)).GroupBy(role =>
        {
            var parties = participants[role.ObservationId];
            return (parties.Holder, parties.Employer, Organization: parties.Employer.HasValue
                ? (Guid?)null : parties.LegalUnit ?? parties.Organization, Activity: Key(role));
        });
        foreach (var group in groups)
        {
            if (!group.Any(r => r.Requested))
                continue;

            var roles = group.OrderByDescending(r => participants[r.ObservationId].LegalUnit is not null)
                .ThenByDescending(r => participants[r.ObservationId].Siren is not null)
                .ThenBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Filing, StringComparer.Ordinal)
                .ThenBy(r => r.Version, StringComparer.Ordinal).ThenBy(r => r.ExternalId, StringComparer.Ordinal).ToArray();
            if (roles.Length < 2 || roles.Any(r => !r.Complete) ||
                roles.DistinctBy(r => r.PersonId).Count() != roles.Length ||
                roles.DistinctBy(r => (r.Filing, r.Version)).Count() != roles.Length ||
                roles.DistinctBy(r => (r.Digest, r.Locator)).Count() != roles.Length ||
                roles.Any(r => r.Retained != roles[0].Retained) || !ConsistentIdentifiers(roles, participants))
                continue;

            foreach (var witness in roles.Skip(1))
                yield return new(roles[0].ObservationId, witness.ObservationId, true);
        }
    }

    private static bool ConsistentIdentifiers(DeclaredActivity[] roles, Dictionary<long, PositionParticipants> participants)
    {
        var verified = roles.Select(r => participants[r.ObservationId].Siren).OfType<string>();
        var identifiers = roles.SelectMany(r => r.Identifiers.OfType<string>())
            .Concat(verified.Select(m => "siren:" + m)).Distinct(StringComparer.Ordinal).ToArray();
        var sirens = identifiers.Where(id => id.StartsWith("siren:", StringComparison.Ordinal)).Select(id => id[6..]).ToArray();
        var sirets = identifiers.Where(id => id.StartsWith("siret:", StringComparison.Ordinal)).Select(id => id[6..]).ToArray();
        return sirens.Length <= 1 && sirets.Length <= 1 && sirens.All(EntrepriseConnector.IsSiren) &&
               sirets.All(EntrepriseConnector.IsSiret) &&
               (sirens.Length == 0 || sirets.Length == 0 || sirets[0].StartsWith(sirens[0], StringComparison.Ordinal));
    }
}
