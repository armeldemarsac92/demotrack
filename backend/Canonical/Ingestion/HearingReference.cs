namespace Demotrack.Canonical;

internal sealed record HearingReference(DateOnly On, string DateAnchor, string Session, string Paragraph)
{
    internal string Locator => $"Audition du {On:yyyy-MM-dd} · {DateAnchor} / {Session} / {Paragraph}";

    internal string Reference(string url) => FormattableString.Invariant($"{url.Split('#')[0]}#{Session}@{On:yyyy-MM-dd}");
}
