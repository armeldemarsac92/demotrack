using System.Globalization;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CareerRole(long Id, Guid PersonId, Guid? OrganizationId, string? OrganizationKey,
    string? OfficeType, string NormalizedTitle, string Kind, string Status, string Assertion, string Source,
    string SourceKey, string? OfficeSector, DateTime? Start, DateTime? End, string? StartPrecision, string? EndPrecision,
    string? StartRaw, string? EndRaw, bool Conflict, DateTime? Observed, bool? Retained)
{
    internal static readonly string[] InstitutionalKinds =
    [
        "administrative_assignment", "ministerial_cabinet", "ministerial_office", "parliamentary_mandate",
        "public_mandate", "elected_mandate", "professional_affiliation", "documented_position"
    ];

    internal string? Sector => Kind is "administrative_assignment" or "ministerial_cabinet" or "ministerial_office"
        or "parliamentary_collaboration" or "elected_mandate" ? "public" : OfficeSector;

    internal Guid? Institution { get; init; }
    internal Guid? LegalUnit { get; init; }
    internal long Episode { get; init; } = Id;
    internal bool Official => Assertion is "official_record" or "official_decision";
    internal bool Parliamentary => Kind is "parliamentary_mandate" or "parliamentary_collaboration";
    internal bool Institutional => Official && Sector == "public" && OrganizationId.HasValue &&
        InstitutionalKinds.Contains(Kind) && !string.IsNullOrWhiteSpace(NormalizedTitle);
    private string KeyAuthority => SourceCatalog.Find(Source)?.OrganizationKeyAuthority ?? Source;

    internal bool DistinctOffice(CareerRole other)
    {
        var sameAuthority = KeyAuthority == other.KeyAuthority;
        var sameInstitution = (Institution ?? OrganizationId) == (other.Institution ?? other.OrganizationId) ||
            sameAuthority && OrganizationKey is not null && OrganizationKey == other.OrganizationKey;
        return !sameInstitution ||
            NormalizedTitle != other.NormalizedTitle && (!sameAuthority || SourceKey != other.SourceKey);
    }

    internal bool Lobbying => Kind == "lobbying_representative" && Assertion is "declaration" or "official_record";
    internal bool Cabinet => Kind == "ministerial_cabinet" || Kind == "administrative_assignment" &&
        (string.Equals(OfficeType, "cabinet ministériel", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(OfficeType, "cabinet ministeriel", StringComparison.OrdinalIgnoreCase));

    internal bool Usable => !Conflict && Status != "planned" && !(FirstStart > LastEnd);
    internal bool Precedes(CareerRole next) => LastEnd < next.FirstStart;

    // A dated independent attestation can place an employment after the
    // cabinet. Never turn its observation date into an inferred start.
    internal bool PrecedesAttestation(CareerRole employment) =>
        LastEnd < (employment.FirstStart ?? employment.Observed?.Date);

    internal bool InPeriod(int? fromYear, int? toYear)
    {
        var current = Status == "observed_current" && (Start is null || Observed >= Start) ? Observed : null;
        var firstYear = (Start ?? End ?? current)?.Year;
        var lastYear = (End ?? current ?? Start)?.Year;
        return (fromYear is null || lastYear >= fromYear) && (toYear is null || firstYear <= toYear);
    }

    // Only the interval actually attested by each precision can establish order.
    // In particular an observation date never supplies an employment boundary.
    private DateTime? FirstStart => Start is { } start ? Boundary(start, StartPrecision, StartRaw, false) : null;
    private DateTime? LastEnd => End is { } end ? Boundary(end, EndPrecision, EndRaw, true) : null;

    private static DateTime Boundary(DateTime day, string? precision, string? raw, bool last)
    {
        if (precision == "second" && raw is { Length: >= 8 } &&
            TimeOnly.TryParseExact(raw[^8..], "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return day.Date + time.ToTimeSpan();

        var month = precision == "year" ? (last ? 12 : 1) : day.Month;
        var number = precision is "year" or "month" ? (last ? DateTime.DaysInMonth(day.Year, month) : 1) : day.Day;
        return new DateOnly(day.Year, month, number).ToDateTime(last ? TimeOnly.MaxValue : TimeOnly.MinValue);
    }
}

internal sealed record CareerSupport(Guid Holder, Guid Alias, long Former, long Employment, long Registry, Guid? LegalUnit);
internal sealed record CareerMatch(CareerRole[] Roles, bool Corroborated);

internal sealed class CareerSelection(CanonicalSearch.Query query, Guid[]? organizations)
{
    internal string[]? Sources { get; } = SourceCatalog.CareerSources(query.Source);

    internal CareerMatch? Find(IEnumerable<CareerRole> candidates, IEnumerable<CareerSupport> supports)
    {
        var roles = candidates.Where(role => role.Usable).OrderByDescending(role => role.Start)
            .ThenByDescending(role => role.Observed).ThenBy(role => role.Source, StringComparer.Ordinal)
            .ThenBy(role => role.SourceKey, StringComparer.Ordinal).ToArray();
        if (query.Career == "cabinet-to-lobbying")
        {
            var byId = roles.ToDictionary(role => role.Id);
            var order = roles.Select((role, index) => (role.Id, index)).ToDictionary(x => x.Id, x => x.index);
            var links = supports.Where(link => byId.ContainsKey(link.Former) && byId.ContainsKey(link.Employment)
                    && byId.ContainsKey(link.Registry))
                .OrderBy(link => order[link.Former]).ThenBy(link => order[link.Employment]).ThenBy(link => order[link.Registry]);
            foreach (var link in links)
            {
                var former = byId[link.Former];
                var employment = byId[link.Employment] with { LegalUnit = link.LegalUnit };
                var registry = byId[link.Registry] with { LegalUnit = link.LegalUnit };
                if (former.Cabinet && former.Episode != employment.Episode && former.PrecedesAttestation(employment) &&
                    registry.Lobbying &&
                    (registry.Start is null || former.Precedes(registry)) &&
                    (Matches(former) || Matches(employment) || Matches(registry)))
                    return new([former, employment, registry], true);
            }
        }

        var eligible = roles.Where(Matches).Select(role => role.Id).ToHashSet();
        if (eligible.Count == 0)
            return null;
        foreach (var first in roles)
        {
            foreach (var second in roles)
            {
                if (first.Episode == second.Episode || !Pair(first, second))
                    continue;
                var left = eligible.Contains(first.Id);
                var right = eligible.Contains(second.Id);
                if (query.Career == "institutional" ? left && right : left || right)
                    return new([first, second], false);
            }
        }
        return null;
    }

    private bool Pair(CareerRole first, CareerRole second) => query.Career switch
    {
        "institutional" => first.Institutional && second.Institutional && first.DistinctOffice(second),
        "mixed" => first.Sector == "public" && second.Sector == "private",
        "private-to-public" => first.Sector == "private" && second.Sector == "public" && first.Precedes(second),
        "public-to-private" => first.Sector == "public" && second.Sector == "private" && first.Precedes(second),
        "cabinet-to-lobbying" => first.Cabinet && second.Lobbying && first.Precedes(second),
        "collaboration-to-lobbying" => first.Kind == "parliamentary_collaboration" && second.Lobbying && first.Precedes(second),
        _ => false
    };

    private bool Matches(CareerRole role) =>
        (Sources is null || Sources.Contains(role.Source)) &&
        (query.Sector is null || query.Sector == role.Sector) &&
        (query.RoleKind is null || role.Kind == query.RoleKind || query.RoleKind == "mandate" && role.Kind == "parliamentary_mandate") &&
        (organizations is null || role.OrganizationId is { } office && organizations.Contains(office) ||
            role.LegalUnit is { } unit && organizations.Contains(unit)) &&
        role.InPeriod(query.FromYear, query.ToYear) &&
        query.ProofNature switch
        {
            null => true,
            "official_record" => role.Official,
            "observed" => role.Assertion is "official_record" or "assertion" && !role.Parliamentary,
            "parliamentary-record" => role.Official && role.Parliamentary,
            "institutional-biography" => role.Official && SourceCatalog.Find(role.Source)?.InstitutionalBiography == true,
            _ => role.Assertion == query.ProofNature
        };
}
