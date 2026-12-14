using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Canonical.Ingestion;

internal sealed partial record ReportPage(int Number, string HtmlSha256, string HtmlUrl, int[] Paragraphs)
{
    private const string Archive = "https://www.assemblee-nationale.fr/dyn/opendata/";

    internal bool Matches(byte[] pdf, string sha256, string url, string[] passages)
    {
        if (Number <= 0 || pdf is not { Length: > 0 } ||
            Paragraphs is not { Length: > 0 } || passages is null || passages.Length != Paragraphs.Length ||
            HtmlSha256 is not { Length: 64 } || !HtmlSha256.All(char.IsAsciiHexDigitLower) || Convert.ToHexStringLower(SHA256.HashData(pdf)) != sha256)
            return false;

        var archive = HtmlReference().Match(HtmlUrl ?? "");
        if (!archive.Success ||
            url != FormattableString.Invariant($"{Archive}{archive.Groups["edition"].Value}.pdf#page={Number}"))
            return false;

        try
        {
            using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = false });
            if (Number > document.NumberOfPages)
                return false;

            var text = ContentOrderTextExtractor.GetText(document.GetPage(Number), true);
            var heading = HearingHeading().Match(text);
            if (!heading.Success)
                return false;

            // PDF line wraps are presentation. Match complete lines, not a substring of a different entry.
            var lines = text[(heading.Index + heading.Length)..].Split('\n', StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries).Select(Content)
                .TakeWhile(line => !line.StartsWith("Contribution écrite", StringComparison.OrdinalIgnoreCase) &&
                    !line.StartsWith("Contributions écrites", StringComparison.OrdinalIgnoreCase)).ToArray();
            var position = 0;
            var paragraph = 0;
            for (var index = 0; index < passages.Length; index++)
            {
                if (Paragraphs[index] <= paragraph || string.IsNullOrWhiteSpace(passages[index]))
                    return false;
                paragraph = Paragraphs[index];
                var remaining = Content(passages[index]);
                if (remaining.Length == 0)
                    return false;

                while (position < lines.Length && !remaining.StartsWith(lines[position], StringComparison.Ordinal))
                    position++;
                while (position < lines.Length && remaining.StartsWith(lines[position] + " ", StringComparison.Ordinal))
                    remaining = remaining[(lines[position++].Length + 1)..];
                if (position == lines.Length || lines[position++] != remaining)
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            return false;
        }
    }

    internal bool Identifies(string subject, RawFact fact, string holder, string title)
    {
        var row = fact.Citations.Where(c => c.Passage > 0 && c.Passage <= Paragraphs.Length &&
            subject == $"{HtmlUrl}@{Paragraphs[c.Passage - 1]}").ToArray();
        return DocumentNormalization.Literal(row, holder) is not null && DocumentNormalization.Literal(row, title) is not null;
    }

    internal string Locator(int[] passages) =>
        $"Liste des personnes entendues · page {Number} · § {string.Join(", ", passages.Order().Select(i => Paragraphs[i - 1]))}";

    private static string Content(string text) => string.Join(' ', text.TrimStart(' ', '•', '\uF0B7')
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"\Ahttps://www\.assemblee-nationale\.fr/dyn/opendata/(?<edition>[A-Z0-9]+)\.html#_Toc[0-9]+\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex HtmlReference();

    [GeneratedRegex(@"^[^\S\r\n]*LISTE[^\S\r\n]+DES[^\S\r\n]+PERSONNES[^\S\r\n]+(?:AUDITIONNÉES|ENTENDUES)\b(?:[^\S\r\n]+[^.\r\n]*\p{L})?[^\S\r\n]*\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HearingHeading();
}
