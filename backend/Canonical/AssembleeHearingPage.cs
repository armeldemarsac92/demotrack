using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal static partial class AssembleeHearingPage
{
    internal static readonly HearingReportFormat Format = new("assembly-page:", Matches);
    private const string Archive = "https://www.assemblee-nationale.fr/dyn/opendata/";

    internal static bool Matches(ReportPage page, byte[] pdf, string sha256, string url, string[] passages)
    {
        var (number, htmlSha256, htmlUrl, paragraphs) = page;
        if (number <= 0 || pdf is not { Length: > 0 } ||
            paragraphs is not { Length: > 0 } || passages is null || passages.Length != paragraphs.Length ||
            htmlSha256 is not { Length: 64 } || !htmlSha256.All(char.IsAsciiHexDigitLower) || Convert.ToHexStringLower(SHA256.HashData(pdf)) != sha256)
            return false;

        var archive = HtmlReference().Match(htmlUrl ?? "");
        if (!archive.Success ||
            url != FormattableString.Invariant($"{Archive}{archive.Groups["edition"].Value}.pdf#page={number}"))
            return false;

        try
        {
            using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = false });
            if (number > document.NumberOfPages)
                return false;

            var text = ContentOrderTextExtractor.GetText(document.GetPage(number), true);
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
                if (paragraphs[index] <= paragraph || string.IsNullOrWhiteSpace(passages[index]))
                    return false;
                paragraph = paragraphs[index];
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

    private static string Content(string text) => string.Join(' ', text.TrimStart(' ', '•', '\uF0B7')
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"\Ahttps://www\.assemblee-nationale\.fr/dyn/opendata/(?<edition>[A-Z0-9]+)\.html#_Toc[0-9]+\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex HtmlReference();

    [GeneratedRegex(@"^[^\S\r\n]*LISTE[^\S\r\n]+DES[^\S\r\n]+PERSONNES[^\S\r\n]+(?:AUDITIONNÉES|ENTENDUES)\b(?:[^\S\r\n]+[^.\r\n]*\p{L})?[^\S\r\n]*\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HearingHeading();
}
