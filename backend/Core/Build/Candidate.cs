using System.Text.RegularExpressions;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Le début d'une fonction : son nom et son jour, et la pièce qui le dit.
internal sealed record Start(string Office, string Piece);

// Une mention prête à rapprocher : des attributs et des identifiants, sans le nom de la source.
internal sealed partial record Candidate(Guid Id)
{
    // Ce qu'une pièce dit de la personne sans en faire un fait : la fonction qu'elle tient ce jour-là, et son organisme.
    internal const string HeldOffice = "fonction_tenue", HeldAt = "organisme_tenu";

    internal Name? Name { get; init; }
    internal string? Civility { get; init; }
    internal DateOnly? Birth { get; init; }
    internal IReadOnlyList<MentionIdentifier> Identifiers { get; init; } = [];
    // Repère de l'enregistrement d'origine : deux versions d'un même enregistrement désignent la même personne.
    internal string? Record { get; init; }
    // L'acte officiel qui nomme la personne, ou ceux que la mention cite.
    internal IReadOnlyList<string> Acts { get; init; } = [];
    internal string? Corps { get; init; }
    internal string? Ministry { get; init; }
    internal IReadOnlyList<string> Organizations { get; init; } = [];
    internal IReadOnlyList<string> Offices { get; init; } = [];
    // Ses fonctions au nom précis dont le jour de début est connu, et la pièce qui le dit.
    internal IReadOnlyList<Start> Starts { get; init; } = [];
    // Les mots de ses fonctions et de leurs organismes. Le plus rare que deux mentions partagent dit si elles parlent du même métier.
    internal IReadOnlyList<string> Words { get; init; } = [];
    // La fonction occupée jusque-là, quand la mention la cite.
    internal string? PreviousOffice { get; init; }
    internal int? FirstYear { get; init; }
    internal int? LastYear { get; init; }

    // La date de naissance ne doit apparaître dans aucun journal.
    public override string ToString() => $"Candidate {Id}";

    internal static Candidate[] Prepare(Inputs inputs)
    {
        var organizations = inputs.Organizations.ToDictionary(o => o.Id, o => Comparable(o.Label));
        // Un corps est ce qu'une source donne comme grade. Une qualité n'en est un que si elle est écrite pareil.
        var corps = inputs.People.Select(p => ReadCorps(p.Attributes.GetValueOrDefault("grade"))).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var facts = inputs.Facts.Where(f => f.PersonId is not null).ToLookup(f => f.PersonId!.Value);
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        return [.. inputs.People.Select(person =>
        {
            var held = facts[person.Id].Where(f => f.OrgId is { } org && organizations.ContainsKey(org)).Select(f => organizations[f.OrgId!.Value])
                .Concat(Stated(person, HeldAt).Select(Comparable)).Distinct().ToArray();
            var offices = facts[person.Id].Select(f => f.Title).OfType<string>().Concat(Stated(person, HeldOffice)).Select(Office).Distinct().ToArray();
            var years = facts[person.Id].SelectMany(f => new[] { f.StartsOn?.Year, f.EndsOn?.Year, Year(f.Attributes, "signé_le") })
                .Append(Year(person.Attributes, "déposée_le")).OfType<int>().ToArray();
            var quality = person.Attributes.GetValueOrDefault("qualité");
            // La qualité d'une personne nommée est ce qu'elle quitte. Celle d'un signataire est ce qu'il est : elle compte déjà comme sa fonction.
            var previous = person.Attributes.GetValueOrDefault("fonction_précédente") ?? (person.Attributes.ContainsKey(HeldOffice) ? null : quality);
            return new Candidate(person.Id)
            {
                Name = Names.Read(person.GivenNames, person.FamilyName),
                Civility = person.Civility?.TrimEnd('.').ToLowerInvariant() switch { "m" or "monsieur" => "M.", "mme" or "mlle" or "madame" => "Mme", _ => null },
                Birth = SourceDate.Parse(person.Birth) is { Precision: "day" } birth ? birth.Value : null,
                Identifiers = person.Identifiers,
                Record = $"{person.Source}:{person.Key}",
                Acts = [.. new[] { person.Attributes.GetValueOrDefault("texte"), person.Attributes.GetValueOrDefault("textes_cités") }
                    .OfType<string>().SelectMany(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct()],
                Corps = ReadCorps(person.Attributes.GetValueOrDefault("grade")) ?? (ReadCorps(quality) is { } read && corps.Contains(read) ? read : null),
                Ministry = person.Attributes.GetValueOrDefault("ministère"),
                Organizations = held, Offices = offices,
                Starts = [.. facts[person.Id].Where(f => f.Title is not null && f.StartsPrecision == "day").Select(f => (f, Office: Office(f.Title!)))
                    .Where(f => f.Office.Count(c => c == ' ') >= PreciseWords - 1)
                    .Select(f => new Start($"{f.Office} {f.f.StartsOn:yyyy-MM-dd}", person.Attributes.GetValueOrDefault("texte") ?? f.f.Document.ToString())).Distinct()],
                Words = [.. offices.Concat(held.Select(Singular)).SelectMany(t => t.Split(' ')).Where(w => w.Length > 2 && !w.Any(char.IsDigit)).Distinct().Select(Share)],
                PreviousOffice = previous is null ? null : Office(previous),
                FirstYear = years.Length == 0 ? null : years.Min(), LastYear = years.Length == 0 ? null : years.Max()
            };
        })];

        static string[] Stated(Person person, string name) => person.Attributes.TryGetValue(name, out var value) ? [value] : [];

        // Des millions de mentions répètent les mêmes mots : une seule copie de chacun.
        string Share(string word)
        {
            if (!known.TryGetValue(word, out var copy))
                known.Add(word, copy = word);
            return copy;
        }
    }

    // « Directeur général » se dit dans bien des organismes. À trois mots, la fonction désigne un poste.
    private const int PreciseWords = 3;

    private static int? Year(IReadOnlyDictionary<string, string> attributes, string name) => SourceDate.Parse(attributes.GetValueOrDefault(name))?.Value?.Year;

    // Deux écritures d'un même libellé : sans casse, accents, ponctuation, mots de liaison ni marque du féminin.
    internal static string Comparable(string text) => string.Join(' ', Split(text));

    // Un arrêté qui nomme plusieurs personnes écrit la fonction au pluriel.
    internal static string Office(string title) => Singular(Comparable(title));
    private static string Singular(string text) => string.Join(' ', text.Split(' ').Select(w => w.Length > 3 && w[^1] == 's' ? w[..^1] : w));

    private static IEnumerable<string> Split(string text) => Names.Label(text).Split(' ').Where(w => w.Length > 0 && !Small.Contains(w)).Select(word =>
        Feminine.FirstOrDefault(f => word.Length > f.Ending.Length + 1 && word.EndsWith(f.Ending, StringComparison.Ordinal)) is { Ending: { } ending, Neutral: var neutral }
            ? word[..^ending.Length] + neutral : word);

    // Le corps, sans la classe, le grade ni la position : ils changent au cours d'une carrière.
    private static string? ReadCorps(string? grade) => grade is null ? null
        : string.Join(' ', Split(Position().Split(grade)[0]).Where(w => !Grades.Contains(w) && !w.Any(char.IsDigit))) is { Length: > 0 } corps ? corps : null;

    private static readonly (string Ending, string Neutral)[] Feminine =
        [("trice", "teur"), ("euse", "eur"), ("eure", "eur"), ("ente", "ent"), ("ocate", "ocat"), ("ere", "er"),
        ("ale", "al"), ("effe", "ef"), ("ointe", "oint"), ("ante", "ant"), ("strate", "strat"), ("fete", "fet"), ("ee", "e")];
    private static readonly HashSet<string> Small = ["de", "du", "des", "d", "la", "le", "les", "l", "en", "et", "a", "au", "aux", "pour", "sur"];
    private static readonly HashSet<string> Grades = ["hors", "classe", "cadre", "hc", "grade", "principal", "general", "chef", "divisionnaire", "premier", "deuxieme",
        "second", "troisieme", "re", "e", "eme", "transitoire", "exceptionnel", "exceptionnelle", "normale", "superieur", "honoraire", "stagiaire", "adjoint"];

    [GeneratedRegex(@"[,;(]|\b(?:placée?|détachée?|en service|en position|en disponibilité)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Position();
}
