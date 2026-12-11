using System.Text;

namespace Demotrack.Ingestion;

internal static partial class MobilityDocumentReading
{
    private static void ValidatePublicPassages(IReadOnlyList<MobilityPublicPassage> passages, IReadOnlyList<string> originals)
    {
        Require(passages.Count > 0 && passages.All(passage => passage is not null &&
            passage.Page > 0 && passage.Page <= originals.Count && passage.StartUtf8Offset >= 0 &&
            passage.StartUtf8Offset < passage.EndUtf8Offset), "invalid_approved_passages", Incomplete);

        foreach (var group in passages.GroupBy(passage => passage.Page))
        {
            var bytes = Encoding.UTF8.GetBytes(originals[group.Key - 1]);
            Require(group.All(passage => passage.EndUtf8Offset <= bytes.Length &&
                IsUtf8Boundary(bytes, passage.StartUtf8Offset) && IsUtf8Boundary(bytes, passage.EndUtf8Offset)),
                "invalid_approved_passages", Incomplete);
        }
    }

    private static bool IsUtf8Boundary(byte[] bytes, int offset) =>
        offset == bytes.Length || (bytes[offset] & 0b1100_0000) != 0b1000_0000;

    private static AnchoredCitation[] BindCitations(ReadingCitation[] citations, IReadOnlyList<string> originals,
        NormalizedPage[] pages)
    {
        Require(citations.Length is > 0 and <= 4 && citations.All(citation => citation is not null), "invalid_citations");
        var bound = citations.Select(citation => BindCitation(citation, originals, pages)).ToArray();
        Require(bound.Distinct().Count() == bound.Length, "repeated_citation");
        return bound;
    }

    private static AnchoredCitation BindCitation(ReadingCitation citation, IReadOnlyList<string> originals,
        NormalizedPage[] pages)
    {
        Require(citation.Page > 0 && citation.Page <= pages.Length && citation.Quote.Length is > 0 and <= 1200 &&
            citation.StartUtf8Offset is not < 0, "invalid_citation_anchor");
        var page = pages[citation.Page - 1];
        var original = originals[citation.Page - 1];
        var quote = NormalizeWhitespace(citation.Quote).Text;
        Require(quote.Any(char.IsLetterOrDigit), "empty_citation");

        AnchoredCitation? match = null;
        for (var index = page.Text.IndexOf(quote, StringComparison.Ordinal); index >= 0;
             index = page.Text.IndexOf(quote, index + 1, StringComparison.Ordinal))
        {
            var start = page.SourceIndices[index];
            var end = page.SourceIndices[index + quote.Length - 1] + 1;
            var startUtf8 = Encoding.UTF8.GetByteCount(original.AsSpan(0, start));
            if (citation.StartUtf8Offset is { } givenOffset && givenOffset != startUtf8)
                continue;

            Require(match is null, "ambiguous_citation");
            var endUtf8 = startUtf8 + Encoding.UTF8.GetByteCount(original.AsSpan(start, end - start));
            match = new(citation.Page, startUtf8, endUtf8, original[start..end], quote,
                StartsPage: index == 0, EndsPage: index + quote.Length == page.Text.Length);
            if (citation.StartUtf8Offset is not null)
                break;
        }

        return match ?? throw new ReadingValidationException("citation_not_found_at_anchor", ModelError);
    }

    private static IEnumerable<string> JoinedPassages(AnchoredCitation[] evidence)
    {
        foreach (var citation in evidence)
        {
            yield return citation.Text;
            if (citation.EndsPage)
                foreach (var next in evidence.Where(next => next.StartsPage && next.Page == citation.Page + 1))
                    yield return citation.Text + " " + next.Text;
        }
    }

    private static bool ContainsHolder(string text, ReadingPerson person) =>
        ContainsLabel(text, $"{person.GivenName} {person.FamilyName}") ||
        ContainsLabel(text, $"{person.FamilyName} {person.GivenName}");

    private static bool ContainsLabel(string normalizedText, string literal)
    {
        var label = NormalizeWhitespace(literal).Text;
        if (label.Length == 0)
            return false;
        for (var index = normalizedText.IndexOf(label, StringComparison.Ordinal); index >= 0;
             index = normalizedText.IndexOf(label, index + 1, StringComparison.Ordinal))
        {
            var end = index + label.Length;
            if ((index == 0 || !char.IsLetterOrDigit(normalizedText[index - 1])) &&
                (end == normalizedText.Length || !char.IsLetterOrDigit(normalizedText[end])))
                return true;
        }
        return false;
    }

    private static NormalizedPage NormalizeWhitespace(string original)
    {
        var text = new StringBuilder(original.Length);
        var sourceIndices = new List<int>(original.Length);
        int? whitespaceStart = null;
        for (var index = 0; index < original.Length; index++)
        {
            if (char.IsWhiteSpace(original[index]))
            {
                if (text.Length > 0)
                    whitespaceStart ??= index;
                continue;
            }

            // Collapse only runs of whitespace and retain UTF-16 indices back into the original page.
            if (whitespaceStart is { } separator)
            {
                text.Append(' ');
                sourceIndices.Add(separator);
                whitespaceStart = null;
            }
            text.Append(original[index]);
            sourceIndices.Add(index);
        }
        return new(text.ToString(), sourceIndices.ToArray());
    }

    private sealed record NormalizedPage(string Text, int[] SourceIndices);

    private sealed record AnchoredCitation(int Page, int Start, int End, string Original, string Text, bool StartsPage, bool EndsPage)
    {
        public string Locator => FormattableString.Invariant($"Page {Page}, octets UTF-8 [{Start}, {End}) · « {Original} »");

        public bool Overlaps(AnchoredCitation other) => Page == other.Page && Start < other.End && other.Start < End;

        public bool IsWithin(MobilityPublicPassage approved) =>
            Page == approved.Page && Start >= approved.StartUtf8Offset && End <= approved.EndUtf8Offset;
    }
}
