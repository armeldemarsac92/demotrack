namespace Demotrack.Canonical;

// Authority and reference name the original assertion even on a transcription.
// A primary identifier alone says nothing about who attested another fact.
internal sealed record AttestationOrigin(string Authority, string Reference, bool IsOriginal)
{
    internal bool IsDirect => IsOriginal && !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(Reference);

    // Group original inscriptions by the authority that issued them. Repetition of an
    // inscription is harmless on one established identity, but cannot resolve two holders.
    internal static HashSet<AttestationOrigin> Contested(IEnumerable<(Guid Holder, AttestationOrigin Origin)> records) =>
        records.Distinct()
            .GroupBy(record => record.Origin.Authority.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(record => record.Holder).Distinct().Skip(1).Any())
            .SelectMany(group => group.Select(record => record.Origin))
            .ToHashSet();

    internal static bool Independent(IEnumerable<AttestationOrigin?> origins)
    {
        var authorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var origin in origins)
            if (origin is not { IsDirect: true } || !authorities.Add(origin.Authority.Trim()))
                return false;
        return authorities.Count > 1;
    }
}
