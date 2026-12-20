namespace Demotrack.Canonical.Ingestion;

internal sealed record ReportPage(int Number, string HtmlSha256, string HtmlUrl, int[] Paragraphs)
{
    internal bool Identifies(string subject, RawFact fact, string holder, string title)
    {
        var row = fact.Citations.Where(c => c.Passage > 0 && c.Passage <= Paragraphs.Length &&
            subject == $"{HtmlUrl}@{Paragraphs[c.Passage - 1]}").ToArray();
        return DocumentNormalization.Literal(row, holder) is not null && DocumentNormalization.Literal(row, title) is not null;
    }

    internal string Locator(int[] passages) =>
        $"Liste des personnes entendues · page {Number} · § {string.Join(", ", passages.Order().Select(i => Paragraphs[i - 1]))}";
}
