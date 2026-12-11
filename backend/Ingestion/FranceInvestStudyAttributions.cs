using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Ingestion;

internal static partial class FranceInvestStudyAttributions
{
    private const int MaxPages = 180;
    private const int MaxPageLetters = 50_000;
    private const string NamePart = @"\p{Lu}[\p{L}\p{M}]*(?:[’'‐‑-]\p{L}[\p{L}\p{M}]*)*";

    public static IReadOnlyList<FranceInvestStudyRole> Read(byte[] payload, CancellationToken token)
    {
        try
        {
            using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is < 1 or > MaxPages)
                throw new InvalidDataException("La pagination de l’étude France Invest dépasse les limites de lecture.");

            var roles = new List<FranceInvestStudyRole>();
            var readable = false;
            for (var number = 1; number <= pdf.NumberOfPages; number++)
            {
                token.ThrowIfCancellationRequested();
                var page = pdf.GetPage(number);
                if (page.Letters.Count > MaxPageLetters)
                    throw new InvalidDataException("Le texte d’une page de l’étude France Invest dépasse les limites de lecture.");
                if (page.Rotation.Value != 0 || !page.Letters.Any(letter => letter.Value.Any(char.IsLetter)))
                    continue;

                readable = true;
                var words = page.GetWords(NearestNeighbourWordExtractor.Instance).ToArray();
                var blocks = RecursiveXYCut.Instance.GetBlocks(words)
                    .OrderByDescending(block => block.BoundingBox.Top).ThenBy(block => block.BoundingBox.Left).ToArray();
                if (blocks.Any(block => block.TextLines.Any(line => ContactHeading().IsMatch(line.Text.Trim()))))
                    continue;

                var candidates = new List<Caption>();
                foreach (var block in blocks)
                {
                    token.ThrowIfCancellationRequested();
                    if (ReadAttribution(block) is { } role && FindEditorialBlock(block, blocks) is { } editorial)
                        candidates.Add(new Caption(role.Given, role.Family, role.Title, role.Organization, editorial));
                }

                var ordinal = 0;
                foreach (var group in candidates.GroupBy(candidate => candidate.Editorial))
                {
                    if (group.Count() != 1)
                        continue;

                    var role = group.Single();
                    var locator = FormattableString.Invariant($"Page PDF {number}, bloc d’attribution {++ordinal}");
                    roles.Add(new FranceInvestStudyRole(role.Given, role.Family, role.Title, role.Organization, locator));
                }
            }
            if (!readable)
                throw new InvalidDataException("Le PDF de l’étude France Invest ne contient aucune page de texte exploitable.");

            return roles;
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            throw new InvalidDataException("Le PDF de l’étude France Invest ne peut pas être lu.", error);
        }
    }

    private static (string Given, string Family, string Title, string Organization)? ReadAttribution(TextBlock block)
    {
        // A stand-alone, three-line caption can share its bounding box with a smaller contact line.
        // Read the three professional lines only. Unexplained continuation makes the caption ambiguous.
        var lines = block.TextLines;
        if (lines.Count < 3 || lines.Skip(3).Any(line => !line.Text.Contains('@')))
            return null;

        var name = lines[0].Text.Trim();
        var title = lines[1].Text.Trim().TrimEnd(',').TrimEnd();
        var organization = lines[2].Text.Trim();
        var person = PersonName().Match(name);
        if (!person.Success || !ProfessionalTitle().IsMatch(title) || !OrganizationName().IsMatch(organization) ||
            ProfessionalTitle().IsMatch(organization) || ContactLabel().IsMatch(organization) || IncompleteTitle().IsMatch(title))
        {
            return null;
        }

        var label = lines[0].Words[0].Letters[0];
        var role = lines[1].Words[0].Letters[0];
        var employer = lines[2].Words[0].Letters[0];
        var spaceToRole = label.StartBaseLine.Y - role.StartBaseLine.Y;
        var spaceToEmployer = role.StartBaseLine.Y - employer.StartBaseLine.Y;
        var size = role.PointSize;
        if (size <= 0 || label.FontName?.Contains("bold", StringComparison.OrdinalIgnoreCase) != true ||
            label.FontName == role.FontName || role.FontName != employer.FontName ||
            Math.Abs(label.StartBaseLine.X - role.StartBaseLine.X) > size * 0.35 ||
            Math.Abs(role.StartBaseLine.X - employer.StartBaseLine.X) > size * 0.35 ||
            Math.Abs(size - employer.PointSize) > size * 0.1 ||
            spaceToRole < size * 0.8 || spaceToRole > size * 1.6 ||
            spaceToEmployer < size * 0.8 || spaceToEmployer > size * 1.6)
        {
            return null;
        }

        return (person.Groups["given"].Value, person.Groups["family"].Value, title, organization);
    }

    private static TextBlock? FindEditorialBlock(TextBlock caption, TextBlock[] blocks)
    {
        var box = caption.BoundingBox;
        var lineSize = caption.TextLines[1].Words[0].Letters[0].PointSize;
        TextBlock? nearest = null;
        double best = 0, second = 0;
        foreach (var block in blocks)
        {
            var prose = block.BoundingBox;
            var gap = Math.Max(prose.Left - box.Right, box.Left - prose.Right);
            var overlap = Math.Min(prose.Top, box.Top) - Math.Max(prose.Bottom, box.Bottom);
            if (gap < lineSize || gap > box.Width || overlap < lineSize || prose.Width < 16 * lineSize ||
                block.TextLines.Count(line => line.Words.Count >= 8) < 3)
                continue;

            var score = overlap / gap;
            if (score > best)
            {
                second = best;
                best = score;
                nearest = block;
            }
            else if (score > second)
            {
                second = score;
            }
        }

        // A caption must sit alongside one clearly better aligned block of editorial prose.
        return best > second * 1.1 ? nearest : null;
    }

    private sealed record Caption(string Given, string Family, string Title, string Organization, TextBlock Editorial);

    [GeneratedRegex($@"\A(?<given>{NamePart}) (?<family>(?:(?:de|du|des|la|le|van|von) |[dl][’'])*{NamePart})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\A(?:(?:co[ -]?)?(?:président(?:e)?|fondateur|fondatrice|directeur|directrice|gérant(?:e)?)|" +
        @"associé(?:e)?|responsable|chef(?:fe)?|" +
        @"conseiller|conseillère|consultant(?:e)?|secrétaire général(?:e)?|économiste|analyste|" +
        @"(?:co[ -]?)?founder|(?:managing )?director|(?:managing )?partner|head of|chair(?:man|woman|person)?|CEO|CFO|CTO)" +
        @"(?:[ ,][\p{L}\p{M}\p{N}'’ .,&()‐‑-]{0,89})?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProfessionalTitle();

    [GeneratedRegex(@"\A(?=[^\p{L}]*\p{L})[\p{Lu}\p{N}][\p{L}\p{M}\p{N}'’ .,&+()‐‑-]{0,89}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationName();

    [GeneratedRegex(@"\b(?:de(?: la)?|du|des|of|at|chez)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IncompleteTitle();

    [GeneratedRegex(@"\A(?:contacts?|t[ée]l(?:[ée]phone)?|mobile|fax|courriel|e-?mail|www)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ContactLabel();

    [GeneratedRegex(@"\A(?:contacts?(?: presse| médias?)?|équipe de l’étude|pour (?:plus d’informations|nous contacter))(?:\s*[:–-])?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ContactHeading();
}
