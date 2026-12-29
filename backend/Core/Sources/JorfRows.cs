using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Un article du Journal officiel et l'acte qui le contient. Ses lignes n'ont plus de date de naissance.
internal sealed record JorfArticle(string Id, string TextId, string Title, string? Nor, string? Signed, string Published, string[] Lines)
{
    // Le membre du Gouvernement qui a signé la composition de son cabinet.
    internal PersonMention? Minister { get; init; }
    internal int Year => int.Parse(Published[..4], CultureInfo.InvariantCulture);
    // La page d'un acte publié ailleurs qu'au Journal officiel.
    internal string? Address { get; init; }
    internal string Page => Address ?? $"https://www.legifrance.gouv.fr/jorf/article_jo/{Id}";
}

// Un rectificatif : l'acte visé, désigné par son titre et sa date, et chaque remplacement. Document : le fichier qui le contient.
internal sealed record JorfCorrection(string Id, string Act, string? Signed, string Published, string[][] Changes, Guid Document = default)
{
    internal const string Kind = "rectificatif";
}

// Des mesures lues aux lignes de la base, quelle que soit la façon de les lire.
internal static partial class JorfRows
{
    // Ce qu'un acte fait d'une fonction : attribut « mesure ».
    internal const string Appointment = "nomination", Departure = "fin de fonctions";

    private const int LongestExcerpt = 600;
    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static IEnumerable<Row> Write(JorfArticle article, IEnumerable<JorfMeasure> measures, JorfCorrection[]? corrections = null)
    {
        var (seen, signed) = (new Dictionary<(int, string), int>(), false);
        foreach (var read in measures.Where(m => m.Family is not null))
        {
            var measure = read with
            {
                Quality = Addresses.Free(read.Quality), Previous = Addresses.Free(read.Previous), Place = Addresses.Free(read.Place),
                Organization = Addresses.Named(read.Organization)
            };
            var name = measure.Given is null ? measure.Family! : $"{measure.Given} {measure.Family}";
            // La clé ne dépend que de la place du nom : une nouvelle lecture du même article la garde.
            var place = (measure.Line, Names.Label(name));
            var rank = seen[place] = seen.GetValueOrDefault(place) + 1;
            var key = $"{article.Id}:{Ids.From($"{measure.Line + 1}", place.Item2, $"{rank}"):N}";
            var locator = $"{article.Id}, alinéa {measure.Line + 1}";
            var excerpt = Excerpt(article.Lines, measure);
            var context = new[] { ("texte", article.TextId), ("nor", article.Nor), ("ministère", article.Nor?[..3]) };
            // Le numéro de texte et le NOR décrivent l'acte, jamais la personne.
            var person = new PersonMention(key, locator, excerpt, name, measure.Given ?? "", measure.Family!)
            {
                Civility = measure.Civility, Attributes = Attributes([("qualité", measure.Quality), ("fonction_précédente", measure.Previous), ("textes_cités", Government(article)), .. context])
            };
            yield return person;
            // Un membre du Gouvernement : son ministère a le nom de sa fonction.
            var portfolio = measure.Organization is null || measure.Deduced ? JorfPowers.Portfolio(measure.Title) : null;
            var organization = (portfolio ?? measure.Organization) is not { } label ? null : new OrgMention(key, locator, excerpt, label)
            {
                Attributes = Attributes(("lieu", measure.Place), ("ministère", article.Nor?[..3]), (Organizations.Guessed, measure.Deduced || portfolio is not null ? "fonction" : null))
            };
            if (organization is not null)
                yield return organization;
            var minister = measure.End ? null : article.Minister;
            if (minister is not null && !signed)
                yield return minister;
            signed |= minister is not null;
            var date = Day(measure.Date);
            var situation = JorfSituations.Read(article.Lines[measure.Line], measure.Family!, measure.Title, measure.End);
            yield return Fact(key, locator, excerpt, article.Published, article.Page);
            // Les deux pièces : l'acte, et le rectificatif qui change cette ligne.
            foreach (var (correction, change) in (corrections ?? []).SelectMany(c => c.Changes.Select(change => (c, change))).Where(c => Correct(article.Lines[measure.Line], c.change) != article.Lines[measure.Line]).Take(1))
                yield return Fact($"{correction.Id}:{key}", correction.Id, Addresses.Without(change[2]), correction.Published, $"https://www.legifrance.gouv.fr/jorf/article_jo/{correction.Id}") with { Document = correction.Document };

            Claim Fact(string key, string locator, string excerpt, string published, string page) => new(key, locator, excerpt, "fonction")
            {
                Person = person, Org = organization, OtherPerson = minister, Title = measure.Title, Starts = measure.End ? null : date, Ends = measure.End ? date : null,
                Attributes = Attributes(("mesure", measure.End ? Departure : Appointment), (JorfSituations.Name, situation),
                    ("acte", article.Title), ("texte", article.TextId), ("signé_le", article.Signed), ("publié_le", published), ("page", page))
            };
        }
    }

    // Un décret qui forme ou remanie le Gouvernement est aussi connu par sa date : une autre source fait commencer la fonction le jour où il paraît, ou le jour où il est signé.
    internal static string GovernmentOf(string day) => $"Gouvernement_du_{day}";

    private static string? Government(JorfArticle article) => Forming().IsMatch(article.Title)
        ? string.Join(' ', new[] { article.Signed, article.Published }.OfType<string>().Distinct().Select(GovernmentOf)) : null;

    // La ligne qui nomme la personne, précédée de l'intertitre quand la fonction n'y est pas. Une longue ligne est coupée autour du nom.
    private static string Excerpt(IReadOnlyList<string> lines, JorfMeasure measure)
    {
        var line = Addresses.Without(lines[measure.Line]);
        if (line.Length > LongestExcerpt)
        {
            var start = Math.Clamp(line.IndexOf(measure.Family!, StringComparison.OrdinalIgnoreCase) - LongestExcerpt / 3, 0, line.Length - LongestExcerpt);
            line = (start > 0 ? "… " : "") + line.Substring(start, LongestExcerpt).Trim() + (start + LongestExcerpt < line.Length ? " …" : "");
        }
        var heading = measure.Title is null || line.Contains(measure.Title, StringComparison.OrdinalIgnoreCase) ? null : lines.Take(measure.Line).LastOrDefault(l => l.EndsWith(':') && l.Length <= LongestExcerpt);
        return heading is null ? line : $"{Addresses.Without(heading)} {line}";
    }

    // Une seule date d'effet, lisible. « Jusqu'au » dit une fin prévue, pas un début.
    internal static SourceDate? Day(string? raw) => raw is not null && !raw.Contains("jusqu", StringComparison.OrdinalIgnoreCase) && Days().Matches(raw) is [var only]
        && DateOnly.TryParseExact(only.Value.Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var day)
            ? new(only.Value, day, "day") : null;

    private static IReadOnlyDictionary<string, string> Attributes(params ReadOnlySpan<(string Name, string? Value)> values)
    {
        var kept = new Dictionary<string, string>();
        foreach (var (name, value) in values)
            if (!string.IsNullOrWhiteSpace(value))
                kept.Add(name, value);
        return kept;
    }

    // « Au lieu de : « A », lire : « B » » et « Après : « A », ajouter : « B » ». Vide si l'article ne corrige pas un acte de cette façon.
    internal static JorfCorrection? ReadCorrection(JorfArticle article)
    {
        if (!Corrected().IsMatch(article.Title))
            return null;
        var changes = Changes().Matches(string.Join(' ', article.Lines)).Select(m => new[]
            { Trim(m.Groups["old"].Value), m.Groups["after"].Success ? $"{Trim(m.Groups["old"].Value)}, {Trim(m.Groups["new"].Value)}" : Trim(m.Groups["new"].Value), m.Value })
            .Where(c => c[0].Length > 0 && c[1].Length > 0).ToArray();
        return changes.Length == 0 ? null : new(article.Id, Act(article.Title), article.Signed, article.Published, changes);

        static string Trim(string text) => text.Trim(' ', '.', '…');
    }

    internal static Activity Write(JorfCorrection correction, JorfArticle article) => new(correction.Id, correction.Id, Addresses.Without(string.Join(' ', article.Lines)), JorfCorrection.Kind, article.Title)
    {
        Starts = SourceDate.Parse(article.Published), Details = new Dictionary<string, string> { ["correction"] = JsonSerializer.Serialize(correction, Plain) }
    };

    // Les rectificatifs connus, par l'acte qu'ils visent.
    internal static ILookup<(string, string?), JorfCorrection> Load(IEnumerable<string> kept) => kept.Order(StringComparer.Ordinal).Select(k => JsonSerializer.Deserialize<JorfCorrection>(k)!).ToLookup(c => (c.Act, c.Signed));

    internal static string Act(string title) => Names.Label(Corrected().Replace(title, ""));

    internal static string Correct(string line, string[] change) => line.Replace(change[0], change[1], StringComparison.Ordinal);

    [GeneratedRegex(@"\s*\(?\s*rectificatifs?\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex Corrected();

    [GeneratedRegex(@"(?:au lieu de(?: lire)?|(?<after>après))\s*:?\s*(?:«|<<)\s*(?<old>[^«»<>]+?)\s*(?:»|>>)\s*[,;.]?\s*(?:il (?:faut|convient de) )?(?(after)(?:ajouter|insérer)|(?:lire|écrire))\s*:?\s*(?:«|<<)\s*(?<new>[^«»<>]+?)\s*(?:»|>>)", RegexOptions.IgnoreCase)]
    private static partial Regex Changes();

    [GeneratedRegex(@"\ADécrets? du .{5,40} (?:relatifs? à la composition du Gouvernement|portant nomination du Premier ministre)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Forming();

    [GeneratedRegex(@"\b\d{1,2}(?:er)? \p{L}+ \d{4}\b")]
    private static partial Regex Days();
}
