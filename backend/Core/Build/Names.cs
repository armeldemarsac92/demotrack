using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Core.Build;

// Un nom prêt à comparer. First : premier prénom. Others : prénoms suivants. Families : nom de naissance et nom d'usage.
// L'écriture d'origine reste dans la mention : elle seule est affichée.
internal sealed record Name(string First, IReadOnlyList<string> Others, IReadOnlyList<Family> Families);

// Key : le nom sans particule, collé, pour que « Le Monier » et « Lemonier » se rejoignent. Parts : ses composants.
internal sealed record Family(string Key, IReadOnlyList<string> Parts);

// Deux noms de famille proches sans être égaux : « Martin » et « Martin-Durand », ou une lettre d'écart.
internal enum Closeness { None, Compound, Letter }

internal static partial class Names
{
    private static readonly HashSet<string> Particles = ["de", "du", "des", "d"];

    // Rend null quand la source ne donne pas de nom lisible.
    internal static Name? Read(string given, string family)
    {
        (given, family) = (Repair(given), Repair(family));
        // Une précision entre parenthèses distingue des homonymes : « Martin (Gironde) ». Elle ne fait pas partie du nom.
        family = Parentheses().Replace(family, " ");
        given = Rank().Replace(given.Trim(), "");

        // « Frédéric de » + « CARMOY » : la particule revient au nom.
        var words = given.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && Particles.Contains(Letters(words[^1])) && char.IsLower(words[^1][0]))
        {
            family = $"{words[^1]} {family}";
            words.RemoveAt(words.Count - 1);
        }

        var names = GivenNames(string.Join(' ', words));
        var families = MarriedName().Split(family).Select(ReadFamily).OfType<Family>().DistinctBy(f => f.Key).ToArray();
        return names.Count == 0 || families.Length == 0 ? null : new(names[0], [.. names.Skip(1)], families);
    }

    // Le Journal officiel écrit aussi « Giraud (Pierre, Laurent) » : nom, puis prénoms.
    internal static (string Given, string Family)? ReadListed(string text) =>
        Listed().Match(text) is { Success: true } match
            ? (Spaces().Replace(match.Groups["given"].Value.Replace(',', ' '), " ").Trim(), match.Groups["family"].Value.Trim()) : null;

    // Un trait d'union colle deux prénoms. « Jean Louis » et « Marie Claire » s'écrivent souvent sans lui.
    private static List<string> GivenNames(string given)
    {
        var names = new List<string>();
        foreach (var part in given.Split(','))
        {
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Letters).Select(w => w.Replace(" ", "")).Where(w => w != "").ToList();
            if (names.Count == 0 && words is ["jean" or "marie", _, ..])
                words = [words[0] + words[1], .. words.Skip(2)];
            names.AddRange(words);
        }
        return names;
    }

    private static Family? ReadFamily(string family)
    {
        var parts = Letters(family).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // « de La Tour » et « La Tour » se rejoignent. « Le Martin » et « Martin » restent distincts.
        while (parts.Count > 1 && Particles.Contains(parts[0]))
            parts.RemoveAt(0);
        return parts.Count == 0 ? null : new(string.Concat(parts), parts);
    }

    // En dessous de ces longueurs, trop de noms différents se ressemblent.
    private const int ShortestPart = 4;
    private const int ShortestKey = 5;

    internal static Closeness Compare(Family a, Family b) => a.Key == b.Key ? Closeness.None
        : (a.Parts.Count > 1 || b.Parts.Count > 1) && SharedParts(a, b).Any() ? Closeness.Compound
        : a.Key.Length >= ShortestKey && b.Key.Length >= ShortestKey && OneLetterApart(a.Key, b.Key) ? Closeness.Letter : Closeness.None;

    internal static IEnumerable<string> SharedParts(Family a, Family b) => LongParts(a).Intersect(LongParts(b));

    // Deux noms proches ont toujours une de ces clés en commun : un composant, ou le nom privé d'une lettre.
    internal static IEnumerable<string> NearKeys(Family family) => LongParts(family).Select(p => $"={p}")
        .Concat(family.Key.Length < ShortestKey ? [] : Enumerable.Range(0, family.Key.Length).Select(i => family.Key.Remove(i, 1)).Append(family.Key)).Distinct();

    // « Saint » introduit un nom, comme une particule : il n'en est pas un composant.
    private static IEnumerable<string> LongParts(Family family) => family.Parts.Where(p => p.Length >= ShortestPart && p is not ("saint" or "sainte"));

    private static bool OneLetterApart(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1)
            return false;
        var start = a.Zip(b).TakeWhile(pair => pair.First == pair.Second).Count();
        var (x, y) = a.Length >= b.Length ? (a, b) : (b, a);
        return x.AsSpan(start + 1).SequenceEqual(y.AsSpan(x.Length == y.Length ? start + 1 : start));
    }

    // Minuscules sans accent. Tout ce qui n'est pas une lettre sépare deux mots.
    internal static string Letters(string text) => Simplify(text, char.IsLetter);

    // Un libellé garde ses chiffres : « SDIS 01 » et « SDIS 02 » sont deux organismes.
    internal static string Label(string text) => string.Join(' ', Simplify(text, char.IsLetterOrDigit).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string Simplify(string text, Func<char, bool> kept)
    {
        var letters = new StringBuilder();
        foreach (var c in text.Replace("œ", "oe").Replace("Œ", "OE").Replace("æ", "ae").Replace("Æ", "AE").Normalize(NormalizationForm.FormD))
            if (kept(c))
                letters.Append(char.ToLowerInvariant(c));
            else if (char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                letters.Append(' ');
        return Spaces().Replace(letters.ToString(), " ").Trim();
    }

    // « VÃ©ronique » : du texte UTF-8 relu dans le mauvais encodage par le producteur.
    private static string Repair(string text) => text.Contains('Ã') && text.All(c => c < 256)
        && Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text)) is var repaired && !repaired.Contains('\uFFFD') ? repaired : text.Contains('<') ? "" : text;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"\A(?:(?:dr|docteur|pr|professeur|me|maître)\b\.?\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Rank();

    [GeneratedRegex(@"\s(?:épouse|epouse|ép\.|ep\.|veuve|née?|nom d['’]usage)\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarriedName();

    [GeneratedRegex(@"\A(?:(?:M\.|Mme|Mlle)\s+)?(?<family>[^()]+?)\s*\((?<given>[^()]+)\)\z")]
    private static partial Regex Listed();
}
