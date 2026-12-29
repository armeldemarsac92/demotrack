using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Demotrack.Core.Sources;

// Un paragraphe et la page où il commence.
internal sealed record Paragraph(int Page, string Text);

// Le texte d'un PDF sur une colonne, rendu en paragraphes. running : le haut et le bas de chaque page, à écarter.
internal static partial class PdfText
{
    // Un exposant (« n° », « 1er ») est cinq points au-dessus de sa ligne, au plus.
    private const double SameLine = 5;
    // Une ligne va jusqu'au bord quand il ne reste pas la place d'un mot.
    private const double LastWord = 60;

    private sealed record Line(string Text, double Right);

    internal static IReadOnlyList<Paragraph> Read(byte[] pdf, Regex running)
    {
        using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        var read = new List<Paragraph>();
        foreach (var page in document.GetPages())
            Join(read, page.Number, [.. Lines(page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text))).Where(l => !running.IsMatch(l.Text))]);
        return read;
    }

    private static IEnumerable<Line> Lines(IEnumerable<Word> words)
    {
        var line = new List<Word>();
        foreach (var word in words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
        {
            if (line.Count > 0 && line[0].BoundingBox.Bottom - word.BoundingBox.Bottom > SameLine)
            {
                yield return Close(line);
                line.Clear();
            }
            line.Add(word);
        }
        if (line.Count > 0)
            yield return Close(line);

        // L'exposant est un mot à part : « n o 12 », « 1 er mai ».
        static Line Close(List<Word> line) => new(Raised().Replace(string.Join(' ', line.OrderBy(w => w.BoundingBox.Left).Select(Written)).Normalize(NormalizationForm.FormC),
            m => m.Value[0] == '1' ? "1er" : $"{m.Value[0]}°"), line.Max(w => w.BoundingBox.Right));
    }

    // Certains fichiers nomment « f_i » le signe « fi », et il n'en reste que « f ». Sa largeur le trahit. « fl » ne se voit que devant u, i, o et x : « influer », « conflit », « flore », « réflexe ».
    private static string Written(Word word)
    {
        if (!word.Text.Contains('f'))
            return word.Text;
        var letters = word.Letters;
        return string.Concat(letters.Select((letter, i) => letter.Value != "f" || letter.Width < 0.5 * letter.PointSize ? letter.Value
            : i + 1 < letters.Count && letters[i + 1].Value is "u" or "i" or "o" || i + 2 < letters.Count && letters[i + 2].Value == "x" ? "fl" : "fi"));
    }

    private static void Join(List<Paragraph> read, int page, Line[] lines)
    {
        if (lines.Length == 0)
            return;
        var edge = lines.Max(l => l.Right) - LastWord;
        Line? previous = null;
        foreach (var line in lines)
        {
            if (previous is not null && previous.Right >= edge && !Ended().IsMatch(previous.Text) && !Begins(line.Text, previous.Text))
                read[^1] = read[^1] with { Text = Glue(read[^1].Text, line.Text) };
            else
                read.Add(new(page, line.Text));
            previous = line;
        }
    }

    // Une liste met chaque personne au début d'une ligne. Après une virgule ou « à », c'est la phrase qui continue.
    private static bool Begins(string line, string previous) => Item().IsMatch(line) || Someone().IsMatch(line) && !Pending().IsMatch(previous);

    // « pharma- » puis « ceutiques » : la césure disparaît. « Saint- » puis « Denis » : le trait d'union reste.
    private static string Glue(string text, string next) => text is [.., var letter, '-'] && char.IsLetter(letter)
        ? (char.IsLower(next[0]) ? text[..^1] : text) + next : $"{text} {next}";

    [GeneratedRegex(@"\b(?:[nN] ?o|1 ?er)(?= |\z)")]
    private static partial Regex Raised();

    [GeneratedRegex(@"[.;:]\s*\z")]
    private static partial Regex Ended();

    [GeneratedRegex(@"\A(?:[–—•−-]\s|\d{1,2}[°).]\s|Vu\s|Article\s\d)")]
    private static partial Regex Item();

    [GeneratedRegex(@"\A(?:MM?\.|Mmes?|Mlles?|Monsieur|Madame)\s")]
    private static partial Regex Someone();

    [GeneratedRegex(@"(?:,|\b(?:à|et|ou|de|par|que|avec|pour))\s*\z")]
    private static partial Regex Pending();
}
