namespace Demotrack.Canonical.Ingestion;

// Coverage concerns a possible correction, never admission of an independent
// fact. A missing reading without subject keys can contest any target in its
// publication. Once keys are known, only those subjects remain unresolved.
internal sealed class PositionReviewCoverage
{
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private bool unidentified;

    internal bool Complete => !unidentified && pending.Count == 0;

    internal void AwaitReading(IEnumerable<string>? subjects)
    {
        if (subjects is null)
            unidentified = true;
        else
            pending.UnionWith(subjects);
    }

    internal bool CanCompare(string subject) => !unidentified && !pending.Contains(subject);
}
