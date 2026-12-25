namespace Demotrack.Ingestion;

internal sealed record HearingPassage(string Locator, string Text, HearingReference? Hearing = null, bool DateContextInterrupted = false)
{
    public override string ToString() => nameof(HearingPassage);
}

// A source edition is verified independently of any interpretation of its text.
// Only the explicitly selected passages, if any, are persisted as analysis input.
internal sealed record HearingAsset(ObservationDocument Document, DateOnly? DepositedOn, string Cover,
    HearingPassage[] Passages, byte[]? OriginalDocument = null)
{
    public override string ToString() => nameof(HearingAsset);

    internal string Scope => Document.ExternalId;

    internal HearingPassage[]? Select(string id)
    {
        var pieces = id.Split('|');
        if (pieces.Length is < 2 or > 3 || pieces[0] != Document.Url)
            return null;
        var keys = pieces[1].Split(',');
        if (keys.Length is < 1 or > 100 || keys.Any(string.IsNullOrWhiteSpace) ||
            keys.Distinct(StringComparer.Ordinal).Count() != keys.Length || keys.Any(key =>
                key.Contains("#note-", StringComparison.Ordinal) && !keys.Contains(key.Split("#note-", 2)[0], StringComparer.Ordinal)))
            return null;
        var selected = Passages.Where(p => keys.Contains(p.Locator, StringComparer.Ordinal)).ToArray();
        return selected.Select(p => p.Locator).SequenceEqual(keys, StringComparer.Ordinal) ? selected : null;
    }
}
