using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    internal const string PdfVersionPrefix = "pdf-rules:";
    private const string PdfMappingVersion = PdfVersionPrefix + "1";
    private const int MaxPdfBytes = 8 * 1024 * 1024;
    private const int MaxPdfPages = 180;
    private const int MaxPdfPageLetters = 50_000;
    private const int MaxPdfContentsPage = 10;
    private const int MaxPdfRosterPages = 20;

    private static Uri? ReadIntegralPdfLink(IDocument cover, Uri reportUrl, Match path)
    {
        var reportKey = path.Groups["report"].Value;
        if (reportKey != $"r{path.Groups["year"].Value}-{path.Groups["number"].Value}")
            return null;

        var pagination = cover.QuerySelectorAll(".page-content section.section nav.page-pagination");
        var formatMenus = pagination.SelectMany(nav => nav.QuerySelectorAll(".dropdown-menu")).ToArray();
        if (formatMenus is not [var formats] || pagination.Any(nav => nav.QuerySelector("a.page-link") is not null))
            return null;

        var links = formats.QuerySelectorAll("a.dropdown-item[href]");
        if (links.Any(link => link.GetAttribute("href")!.Contains("_mono.html", StringComparison.OrdinalIgnoreCase)))
            return null;

        var pdfs = links.Where(link => Text(link).StartsWith("PDF", StringComparison.OrdinalIgnoreCase) ||
            link.GetAttribute("href")!.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (pdfs is not [var pdf] || Text(pdf) != "PDF" ||
            !TryReadOfficialLink(reportUrl, pdf.GetAttribute("href"), out var url) || url.Fragment != "")
            return null;

        var stem = reportUrl.AbsolutePath[..^5];
        return url.AbsolutePath == stem + "1.pdf" || url.AbsolutePath == stem + ".pdf" ? url : null;
    }

    private async Task<ObservationSnapshot> ReadPdfAppendixAsync(HttpClient client, Uri reportUrl, Uri pdfUrl,
        string scope, SenateReportEdition edition, Match path, CancellationToken token)
    {
        using var response = await client.GetAsync(pdfUrl, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != pdfUrl || response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Le Sénat n’a pas renvoyé directement le PDF intégral du rapport.");

        await response.Content.LoadIntoBufferAsync(MaxPdfBytes, token);
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        try
        {
            using var pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is < 4 or > MaxPdfPages ||
                !MatchesPdfEdition(ReadPdfPage(pdf, 1, token).Lines, path.Groups["number"].Value, edition))
                throw new InvalidDataException("Le numéro, la session ou la date de dépôt du PDF ne correspond pas au rapport du Sénat.");

            var (heading, first, nextHeading, next) = ReadPdfRosterBounds(pdf, token);
            var closingPage = ReadPdfPage(pdf, next, token);
            if (!HasPdfHeading(closingPage, nextHeading))
                throw new InvalidDataException("La fin de la liste des personnes entendues ne correspond pas au sommaire du PDF du Sénat.");

            var affiliations = new List<Affiliation>();
            var contributionsStarted = false;
            for (var number = first; number < next; number++)
            {
                var page = ReadPdfPage(pdf, number, token);
                if (!HasPdfPageNumber(page) || (number == first && !HasPdfHeading(page, heading)) ||
                    page.Lines.Skip(number == first ? 2 : 1).Any(line => AppendixHeading().IsMatch(line.Text)))
                    throw new InvalidDataException("Les pages de la liste des personnes entendues ne correspondent pas au sommaire du PDF du Sénat.");

                if (!contributionsStarted)
                    contributionsStarted = ReadPdfRosterPage(page, number == first ? 2 : 1, edition.Date, affiliations, token);
            }
            if (affiliations.Count == 0)
                throw new InvalidDataException("Aucune affiliation nominative explicite n’est lisible dans le PDF du Sénat.");

            token.ThrowIfCancellationRequested();
            var document = SenateDocument(scope, (edition.Title, edition.Date), $"{edition.Title} — {heading}", pdfUrl, bytes, PdfMappingVersion);
            return BuildSnapshot(scope, document, reportUrl, pdfUrl, affiliations, edition.Date);
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            throw new InvalidDataException("Le PDF du Sénat ne permet pas une lecture documentaire fiable.", error);
        }
    }

    private static bool MatchesPdfEdition(PdfLine[] lines, string number, SenateReportEdition edition)
    {
        if (lines.Length < 5 || lines[1].Text != "SÉNAT" || lines[2].Text != $"SESSION ORDINAIRE DE {edition.Session}" ||
            lines[4].Text is not ("RAPPORT D’INFORMATION" or "RAPPORT D'INFORMATION"))
            return false;

        var report = PdfReportNumber().Match(lines[0].Text);
        var deposit = PdfDeposit().Match(lines[3].Text);
        return report.Success && report.Groups["number"].Value.TrimStart('0') == number.TrimStart('0') &&
            deposit.Success && DateOnly.TryParseExact(deposit.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal),
                "d MMMM yyyy", French, DateTimeStyles.None, out var date) && date == edition.Date;
    }

    private static (string Title, int First, string NextTitle, int Next) ReadPdfRosterBounds(PdfDocument pdf, CancellationToken token)
    {
        var pages = new List<PdfPage>();
        var contents = new List<(int Number, PdfLine Line, bool IsHeading)>();
        for (var number = 2; number <= Math.Min(MaxPdfContentsPage, pdf.NumberOfPages); number++)
        {
            var page = ReadPdfPage(pdf, number, token);
            pages.Add(page);
            if (!HasPdfPageNumber(page))
                continue;

            contents.AddRange(page.Lines.Skip(1).Select(line => (number, line, line.Bold &&
                IsCentered(line, page.Width) && line.Text.Replace(" ", "", StringComparison.Ordinal) == "SOMMAIRE")));
        }

        var headings = contents.Select((entry, index) => (entry, index)).Where(item => item.entry.IsHeading).ToArray();
        if (headings is not [var start])
            throw new InvalidDataException("Le sommaire imprimé du PDF du Sénat est introuvable.");

        var entries = contents.Skip(start.index + 1)
            .Select(entry => (entry.Number, entry.Line, Entry: PdfContentsEntry().Match(entry.Line.Text)))
            .Where(item => item.Entry.Success).ToArray();
        if (entries.Length == 0)
            throw new InvalidDataException("Le sommaire imprimé du PDF du Sénat ne contient aucun renvoi lisible.");

        // The first listed section must already appear on its numbered body page within the scan.
        // This distinguishes all of the contents pages from a truncated prefix of the contents.
        var firstSection = entries[0];
        var firstBodyPage = ReadPdfPageNumber(firstSection.Entry);
        var body = pages.Find(page => page.Number == firstBodyPage);
        if (firstBodyPage <= firstSection.Number || body is null ||
            !HasPdfHeading(body, firstSection.Entry.Groups["title"].Value) ||
            entries.Any(entry => entry.Number == firstBodyPage) ||
            pages.Any(page => page.Number >= start.entry.Number && page.Number < firstBodyPage &&
                page.Lines.Length > 0 && !HasPdfPageNumber(page)))
            throw new InvalidDataException("La fin du sommaire imprimé du PDF du Sénat ne peut pas être vérifiée.");

        entries = entries.Where(entry => entry.Number < firstBodyPage).ToArray();
        var rosters = entries.Select((entry, index) => (entry, index)).Where(item =>
            AppendixHeading().IsMatch(item.entry.Entry.Groups["title"].Value)).ToArray();
        if (rosters is not [var roster] || roster.index + 1 >= entries.Length)
            throw new InvalidDataException("Le sommaire imprimé ne désigne pas une liste des personnes entendues unique et délimitée.");

        var title = roster.entry.Entry.Groups["title"].Value;
        if (title.EndsWith("contributions écrites", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Le sommaire imprimé mêle auditions et contributions écrites dans une même annexe.");

        var after = entries[roster.index + 1];
        var first = ReadPdfPageNumber(roster.entry.Entry);
        var next = ReadPdfPageNumber(after.Entry);
        var nextHeading = after.Entry.Groups["title"].Value;
        if (first <= Math.Max(roster.entry.Number, after.Number) || next <= first || next > pdf.NumberOfPages ||
            next - first > MaxPdfRosterPages || Math.Abs(after.Line.Left - roster.entry.Line.Left) > 2 ||
            nextHeading != nextHeading.ToUpperInvariant())
            throw new InvalidDataException("Les renvois de pagination de la liste des personnes entendues sont incohérents.");

        return (title, first, nextHeading, next);
    }

    private static int ReadPdfPageNumber(Match entry) => int.Parse(entry.Groups["page"].Value, CultureInfo.InvariantCulture);

    private static bool ReadPdfRosterPage(PdfPage page, int start, DateOnly depositedOn,
        List<Affiliation> affiliations, CancellationToken token)
    {
        DateOnly? hearingOn = null;
        for (var index = start; index < page.Lines.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var line = page.Lines[index];
            if (ContributionLabel().IsMatch(line.Text))
                return true;

            if (line.Bold || !StartsPdfBullet(line.Text))
            {
                hearingOn = line.Bold && !line.HasLargeGap && PdfHearingDate().IsMatch(line.Text)
                    ? ParseHearingDate(line.Text, depositedOn) : null;
                continue;
            }

            var first = index;
            while (index + 1 < page.Lines.Length && IsPdfBulletContinuation(line, page.Lines[index], page.Lines[index + 1]))
                index++;

            if (hearingOn is not { } date || index - first >= 8)
                continue;

            var lines = page.Lines[first..(index + 1)];
            if (lines.Any(item => item.HasLargeGap))
                continue;

            var paragraph = string.Join(' ', lines.Select(item => item.Text));
            if (ReadPdfWitness(paragraph, date, page.Number, first + 1) is { } affiliation)
                affiliations.Add(affiliation);
        }

        return false;
    }

    private static Affiliation? ReadPdfWitness(string paragraph, DateOnly date, int page, int line)
    {
        // A final conjunction can delimit an explicit witness tuple. The employer field does
        // not identify which earlier names or titles belong together.
        if (paragraph.Length > 1200 || !paragraph.EndsWith(';') || paragraph.AsSpan(0, paragraph.Length - 1).Contains(';'))
            return null;

        var text = paragraph[..^1].TrimEnd();
        var employerAt = text.LastIndexOf(", ", StringComparison.Ordinal);
        if (employerAt < 0 || ReadOrganization(text[(employerAt + 2)..]) is not { } organization ||
            !PdfInstitution().IsMatch(organization) || GenericDatedOrganization().IsMatch(organization) ||
            JoinedDatedOrganizations().IsMatch(organization))
            return null;

        var witness = text[..employerAt];
        var finalWitness = FinalPdfWitness().Match(witness);
        if (finalWitness.Success)
        {
            if (!PdfWitnessLead().IsMatch(witness))
                return null;
            witness = witness[(finalWitness.Index + finalWitness.Length)..];
        }

        var candidate = WitnessLine().Match(witness);
        var title = candidate.Groups["role"].Value;
        if (!candidate.Success || title.Contains(',') || ReadRole(title) is not { } role)
            return null;

        return new Affiliation(organization, candidate.Groups["name"].Value, role, 0, date, PdfLocation: (page, line));
    }

    private static bool StartsPdfBullet(string text) =>
        text.Length > 2 && text[0] is '-' or '–' or '—' && text[1] == ' ';

    private static bool IsPdfBulletContinuation(PdfLine first, PdfLine previous, PdfLine next) =>
        !next.Bold && !StartsPdfBullet(next.Text) && !ContributionLabel().IsMatch(next.Text) &&
        Math.Abs(next.Left - first.Left) <= 2 && Math.Abs(next.PointSize - first.PointSize) <= 0.5 &&
        previous.Baseline - next.Baseline >= first.PointSize * 0.8 &&
        previous.Baseline - next.Baseline <= first.PointSize * 1.65;

    private static PdfPage ReadPdfPage(PdfDocument pdf, int number, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = pdf.GetPage(number);
        if (page.Rotation.Value != 0 || page.Letters.Count > MaxPdfPageLetters)
            throw new InvalidDataException("Le format ou le texte d’une page du PDF du Sénat dépasse les limites de lecture.");

        var lines = page.GetWords(NearestNeighbourWordExtractor.Instance)
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .GroupBy(word => Math.Round(word.Letters[0].StartBaseLine.Y, 1))
            .OrderByDescending(group => group.Key)
            .Select(group =>
            {
                var words = group.OrderBy(word => word.Letters[0].StartBaseLine.X).ToArray();
                var wordLetters = words.Select(word => word.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray()).ToArray();
                var letters = wordLetters.SelectMany(word => word).ToArray();
                var size = letters[0].PointSize;
                var hasLargeGap = wordLetters.Zip(wordLetters.Skip(1), (left, right) =>
                    right[0].StartBaseLine.X - left[^1].EndBaseLine.X).Any(gap => gap > size * 1.65);
                return new PdfLine(Normalize(string.Join(' ', words.Select(word => word.Text))),
                    letters[0].StartBaseLine.X, letters[^1].EndBaseLine.X, group.Key, size, hasLargeGap,
                    letters.All(letter => letter.FontName?.Contains("bold", StringComparison.OrdinalIgnoreCase) == true));
            }).ToArray();
        token.ThrowIfCancellationRequested();
        return new PdfPage(number, page.Width, page.Height, lines);
    }

    private static bool HasPdfPageNumber(PdfPage page) => page.Lines is [var first, ..] &&
        first.Text == FormattableString.Invariant($"- {page.Number} -") &&
        first.Baseline > page.Height * 0.88 && IsCentered(first, page.Width);

    private static bool HasPdfHeading(PdfPage page, string heading) => HasPdfPageNumber(page) &&
        page.Lines is [_, var title, ..] && title.Text == heading && title.Bold && !title.HasLargeGap &&
        title.Baseline > page.Height * 0.8 && IsCentered(title, page.Width);

    private static bool IsCentered(PdfLine line, double width) => Math.Abs(line.Left + line.Right - width) <= width * 0.08;

    private sealed record PdfPage(int Number, double Width, double Height, PdfLine[] Lines);
    private sealed record PdfLine(string Text, double Left, double Right, double Baseline, double PointSize,
        bool HasLargeGap, bool Bold);

    [GeneratedRegex(@"\AN° *(?<number>[0-9]{1,4})\z")]
    private static partial Regex PdfReportNumber();

    [GeneratedRegex(@"\AEnregistré à la Présidence du Sénat le (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\z")]
    private static partial Regex PdfDeposit();

    [GeneratedRegex(@"\A(?<title>[^.].{0,179}?)\s*(?:\.\s*){5,350}(?<page>[0-9]{1,3})\z")]
    private static partial Regex PdfContentsEntry();

    [GeneratedRegex(@"\A(?:Lundi|Mardi|Mercredi|Jeudi|Vendredi|Samedi|Dimanche) [0-9]{1,2}(?:er)? \p{L}+ [0-9]{4}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PdfHearingDate();

    [GeneratedRegex(@", et (?=M\.? |Mme\.? )")]
    private static partial Regex FinalPdfWitness();

    [GeneratedRegex(@"\A[-–—] (?:M\.?|Mme\.?|MM\.|Mmes) ")]
    private static partial Regex PdfWitnessLead();

    [GeneratedRegex(@"\A(?:Agence|Ambassade|Association|Direction générale|Fédération|Fondation|Institut|Ministère|Société|Syndicat|Université) .+\z")]
    private static partial Regex PdfInstitution();
}
