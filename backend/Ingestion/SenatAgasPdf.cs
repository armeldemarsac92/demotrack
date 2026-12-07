using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace Demotrack.Ingestion;

internal static partial class SenatAgasPdf
{
    // Coordinates in PDF points for the AGAS letter-size report. Use the actual
    // cell rules to find rows and merged employer cells on each page.
    private const double TableLeft = 142.00;
    private const double TableRight = 470.00;
    private const double RowHeight = 14.95;
    private const double Tolerance = 0.15;

    internal static (DateOnly Edition, int Pages, SenatAgasRow[] Rows) Read(byte[] payload, DateOnly acquiredOn,
        bool alphabetical = false)
    {
        var divider = alphabetical ? 331.65 : 281.10;
        var tableTop = alphabetical ? 657.47 : 638.78;
        string[] expectedHeadings = alphabetical
            ? ["Liste alphabétique des collaborateurs", "A.G.A.S.", "Nom Collaborateur Employeur"]
            : ["Liste des collaborateurs par Sénateur", "A.G.A.S.", "Employeur Nom Collaborateur"];
        using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
        if (pdf.NumberOfPages is < 1 or > 100)
            throw new InvalidDataException("Pagination du PDF AGAS hors limites.");

        DateOnly? edition = null;
        var rows = new List<SenatAgasRow>();
        foreach (var page in pdf.GetPages())
        {
            if (!Near(page.Width, 612) || !Near(page.Height, 792) || page.Rotation.Value != 0)
                throw InvalidPage(page.Number, "format de page inattendu");

            var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
                .Where(word => !string.IsNullOrWhiteSpace(word.Text)).ToArray();
            var rules = page.Paths.Where(path => path.IsStroked).Select(path => path.GetBoundingRectangle())
                .OfType<PdfRectangle>().Where(rule => Near(rule.Top, rule.Bottom)).ToArray();
            var rightRules = CellRules(rules, divider, TableRight, tableTop);
            var leftRules = CellRules(rules, TableLeft, divider, tableTop);
            if (rightRules.Length < 2 || !Near(rightRules[0], tableTop) || leftRules.Length == 0 ||
                !Near(leftRules[^1], rightRules[^1]) ||
                leftRules.Any(left => !rightRules.Skip(1).Any(right => Near(left, right))))
            {
                throw InvalidPage(page.Number, "quadrillage des cellules incohérent");
            }

            var headings = words.Where(word => Baseline(word) >= rightRules[0])
                .GroupBy(word => Math.Round(Baseline(word), 1))
                .OrderByDescending(line => line.Key).Select(CellText);
            if (!headings.SequenceEqual(expectedHeadings))
                throw InvalidPage(page.Number, "titres ou colonnes inattendus");

            var footer = Footer().Match(CellText(words.Where(word => Baseline(word) < rightRules[^1])));
            if (!footer.Success ||
                int.Parse(footer.Groups["page"].Value, CultureInfo.InvariantCulture) != page.Number ||
                !DateOnly.TryParseExact(footer.Groups["date"].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var pageEdition) ||
                pageEdition > acquiredOn || (edition is { } known && known != pageEdition))
            {
                throw InvalidPage(page.Number, "numéro de page ou date d’édition incohérents");
            }
            edition = pageEdition;

            var leftText = "";
            for (var index = 0; index < rightRules.Length - 1; index++)
            {
                if (!Near(rightRules[index] - rightRules[index + 1], RowHeight))
                    throw InvalidPage(page.Number, "hauteur de ligne inattendue");

                var inRow = words.Where(word => Baseline(word) < rightRules[index] &&
                    Baseline(word) >= rightRules[index + 1]).ToArray();
                var left = inRow.Where(word => StartsInColumn(word, TableLeft, divider)).ToArray();
                var right = inRow.Where(word => StartsInColumn(word, divider, TableRight)).ToArray();
                var beginsGroup = index == 0 || leftRules.Any(rule => Near(rule, rightRules[index]));
                if (left.Length + right.Length != inRow.Length || right.Length == 0 ||
                    inRow.Any(word => !Near(Baseline(word), Baseline(right[0]))) ||
                    beginsGroup != (left.Length > 0))
                {
                    throw InvalidPage(page.Number, "ligne de tableau incomplète ou décalée");
                }

                if (beginsGroup)
                    leftText = CellText(left);
                var rightText = CellText(right);
                var employer = alphabetical ? rightText : leftText;
                var collaborator = alphabetical ? leftText : rightText;
                // The footnote marker signals a type of leave. It is not part of the name.
                if (collaborator.EndsWith(" *", StringComparison.Ordinal))
                    collaborator = collaborator[..^2];
                rows.Add(new SenatAgasRow(ReadName(employer, page.Number), ReadName(collaborator, page.Number), page.Number, index + 1));
            }
        }

        return (edition ?? throw new InvalidDataException("Date d’édition AGAS absente."), pdf.NumberOfPages, rows.ToArray());
    }

    private static double[] CellRules(PdfRectangle[] rules, double left, double right, double tableTop) => rules
        .Where(rule => Near(rule.Left, left) && Near(rule.Right, right) && rule.Top < tableTop + Tolerance)
        .Select(rule => rule.Top).OrderDescending().ToArray();

    private static bool StartsInColumn(Word word, double left, double right) =>
        word.Letters[0].StartBaseLine.X >= left && word.Letters[^1].EndBaseLine.X < right;

    private static double Baseline(Word word) => word.Letters[0].StartBaseLine.Y;
    private static bool Near(double observed, double expected) => Math.Abs(observed - expected) < Tolerance;

    private static string CellText(IEnumerable<Word> words) =>
        string.Join(' ', words.OrderBy(word => word.Letters[0].StartBaseLine.X).Select(word => word.Text.Trim()));

    private static string ReadName(string value, int page) => PersonLabel().IsMatch(value)
        ? value
        : throw InvalidPage(page, "libellé de personne inattendu");

    private static InvalidDataException InvalidPage(int page, string problem) =>
        new($"PDF AGAS, page {page} : {problem}.");

    [GeneratedRegex(@"^(?:Edition|Édition) du (?<date>[0-9]{2}/[0-9]{2}/[0-9]{4}) (?:- ?)?(?<page>[0-9]{1,3})(?: ?-)? \(\*\) Congé non rémunéré$", RegexOptions.CultureInvariant)]
    private static partial Regex Footer();

    [GeneratedRegex(@"\A(?:M\.|Mme) \p{L}[\p{L}\p{M}.'’ -]* \p{L}[\p{L}\p{M}.'’ -]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PersonLabel();
}

internal sealed record SenatAgasRow(string EmployerLabel, string CollaboratorDisplayName, int Page, int Row)
{
    internal string Locator => FormattableString.Invariant($"liste_senateurs_collaborateurs.pdf#page={Page}&ligne={Row}");
    internal SenatAgasEmployerCandidate? EmployerCandidate { get; init; }
}
