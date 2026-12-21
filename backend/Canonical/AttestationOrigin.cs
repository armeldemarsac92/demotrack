namespace Demotrack.Canonical;

// Authority and reference name the original assertion even on a transcription.
// A primary identifier alone says nothing about who attested another fact.
internal sealed record AttestationOrigin(string Authority, string Reference, bool IsOriginal)
{
    internal bool IsDirect => IsOriginal && !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(Reference);

    internal static bool Independent(IEnumerable<AttestationOrigin?> origins)
    {
        var authorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var origin in origins)
            if (origin is not { IsDirect: true } || !authorities.Add(origin.Authority.Trim()))
                return false;
        return authorities.Count > 1;
    }
}
