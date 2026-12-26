using System.Globalization;

namespace Demotrack.Core.Build;

// Un indice, avec son poids et la phrase qui l'explique.
internal sealed record Clue(string Text, double Weight);

// Poids d'accord et de désaccord de chaque indice, calculés sur les données réelles (#365). Une valeur absente vaut zéro.
internal sealed record Weights
{
    internal (double Same, double Different) Corps { get; init; } = (2.4, -1.6);
    internal (double Same, double Different) Ministry { get; init; } = (2.4, -0.7);
    internal (double Same, double Different) Organization { get; init; } = (3, 0);
    internal (double Same, double Different) OtherNames { get; init; } = (4, -3);
    internal (double Same, double Different) PreviousOffice { get; init; } = (6, 0);
    // Un nom de famille proche au lieu d'un nom égal. Mesuré sur des paires de même prénom et de même naissance (AGENTS.md).
    internal double Compound { get; init; } = -2.0;
    internal double Letter { get; init; } = -7.4;
    // La même fonction dans deux actes : la part des paires d'une même personne où elle revient, et ce que l'indice peut peser au plus (#651).
    internal (double Repeated, double Most) Office { get; init; } = (0.13, 4);
    internal (double Same, double Different) Civility { get; init; } = (0, -4);
    // Deux naissances différentes ne se pèsent pas : elles interdisent la réunion.
    internal (double Same, double Different) Birth { get; init; } = (9, 0);
}

// Dit si deux mentions de même nom désignent la même personne. Fonction pure : mêmes entrées, même score.
// Offices : la part des mentions qui portent chaque fonction. Une fonction courante ne prouve presque rien, comme un nom courant.
internal sealed class Score(Func<string, string, double> frequency, int distinctNames, Weights? weights = null, IReadOnlyDictionary<string, double>? offices = null)
{
    // Le nombre de personnes attendues dépasse un peu le nombre de noms distincts, à cause des homonymes.
    private const double PeoplePerName = 1.03;
    internal const string Part = "un composant du nom en commun";
    internal const string Typo = "une lettre d'écart dans le nom";
    private readonly Weights weights = weights ?? new();

    internal static double Probability(double score) => 1 / (1 + Math.Exp(-score));

    internal double Total(Candidate a, Candidate b) => Explain(a, b).Sum(c => c.Weight);

    // Vide si les deux mentions n'ont aucun nom commun ni proche.
    internal IReadOnlyList<Clue> Explain(Candidate a, Candidate b)
    {
        if (a.Name is null || b.Name is null || a.Name.First != b.Name.First)
            return [];
        var shared = a.Name.Families.Select(f => f.Key).Intersect(b.Name.Families.Select(f => f.Key)).ToArray();
        var near = shared.Length > 0 ? [] : a.Name.Families.SelectMany(x => b.Name.Families.Select(y => (x, y, Kind: Names.Compare(x, y)))).Where(n => n.Kind != Closeness.None).OrderBy(n => n.Kind).ToArray();
        if (shared.Length == 0 && near.Length == 0)
            return [];
        var share = shared.Length > 0 ? shared.Min(Share) : ShareNear(near[0].x, near[0].y);
        var clues = new List<Clue> { new($"nom porté par {Rate(share)}", -Math.Log(Math.Max(1e-6, distinctNames * PeoplePerName * share))) };
        if (near.Length > 0)
            clues.Add(near[0].Kind == Closeness.Compound ? new(Part, weights.Compound) : new(Typo, weights.Letter));
        Add("même corps", "corps différents", weights.Corps, Agree(a.Corps, b.Corps));
        Add("même ministère", "ministères différents", weights.Ministry, Agree(a.Ministry, b.Ministry));
        Add("même organisme", "organismes différents", weights.Organization, a.Organizations.Count == 0 || b.Organizations.Count == 0 ? null : a.Organizations.Intersect(b.Organizations).Any());
        Add("mêmes prénoms suivants", "prénoms suivants différents", weights.OtherNames, a.Name.Others.Count == 0 || b.Name.Others.Count == 0 ? null
            : a.Name.Others.Zip(b.Name.Others).All(pair => pair.First == pair.Second));
        Add("fonction précédente citée", "", weights.PreviousOffice, Follows(a, b) || Follows(b, a) ? true : null);
        if (offices is not null && a.Offices.Intersect(b.Offices).Select(o => offices.GetValueOrDefault(o)).Where(share => share > 0).DefaultIfEmpty(1).Min() is var held
            && Math.Min(weights.Office.Most, Math.Log(weights.Office.Repeated / held)) is > 0 and var telling)
            clues.Add(new("même fonction", telling));
        Add("même civilité", "civilités différentes", weights.Civility, Agree(a.Civility, b.Civility));
        Add("même naissance", "", weights.Birth, a.Birth is null || b.Birth is null ? null : a.Birth == b.Birth);
        return clues;

        double Share(string family) => frequency(a.Name.First, family);

        // Le plus courant des deux noms, ou du composant qu'ils partagent, dit le risque de confondre.
        double ShareNear(Family x, Family y) =>
            Math.Max(Names.SharedParts(x, y).Select(Share).DefaultIfEmpty(0).Min(), Math.Max(Share(x.Key), Share(y.Key)));

        void Add(string agreed, string opposed, (double Same, double Different) weight, bool? agree)
        {
            if (agree is { } same && (same ? weight.Same : weight.Different) is not 0 and var value)
                clues.Add(new(same ? agreed : opposed, value));
        }
    }

    // « même corps +2,4 » : une ligne lisible, du plus fort au plus faible.
    internal static string Describe(IEnumerable<Clue> clues) => string.Join(" ; ", clues.OrderByDescending(c => Math.Abs(c.Weight))
        .Select(c => $"{c.Text} {c.Weight.ToString("+0.0;−0.0;0", French)}"));

    // L'acte le plus récent cite la fonction tenue dans l'acte le plus ancien. Un intitulé de moins de trois mots est trop vague.
    private static bool Follows(Candidate earlier, Candidate later) => later.PreviousOffice is { } cited
        && earlier.Offices.Any(office => office.Count(c => c == ' ') >= 2 && $" {cited} ".Contains($" {office} ", StringComparison.Ordinal))
        && !(earlier.FirstYear > later.LastYear);

    private static bool? Agree(string? a, string? b) => a is null || b is null ? null : a == b;

    private static string Rate(double share) => share * 1e6 is >= 1 and var millions ? $"{millions.ToString("0", French)} personne{(millions >= 1.5 ? "s" : "")} sur un million" : "moins d'une personne sur un million";

    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
}
