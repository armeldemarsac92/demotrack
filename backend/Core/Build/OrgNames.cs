using System.Text.RegularExpressions;

namespace Demotrack.Core.Build;

// Un libellé d'organisme prêt à comparer. L'écriture d'origine reste dans la mention : elle seule est affichée.
// Key : les mots qui comptent. Form : la forme juridique. Place : une précision de lieu entre parenthèses. Role : le poste, quand la déclaration mélange les deux.
internal sealed record OrgName(string Key, string? Form, string? Acronym, string? Place, string? Role)
{
    // La question à poser à un répertoire : le nom, et le lieu s'il est précisé.
    internal string Asked => Place is null ? Key : $"{Key}|{Place}";

    // « Institut régional d'administration (Bastia) » s'écrit aussi « Institut régional d'administration - Bastia ».
    internal string? Located => Place is null || Place.Any(char.IsDigit) ? null : $"{Key} {OrgNames.Words(Place)}";

    // Le nom que ce sigle abrège, forme comprise : « société nationale des chemins de fer français ».
    internal bool Explains => Acronym is not null && Key.Contains(' ') && OrgNames.IsAcronym(Acronym, Long);
    internal required string Long { get; init; }

    // Un nom propre prend une majuscule. « Train » ou « cabinet », que les actes écrivent surtout sans majuscule, ne désignent aucun organisme précis.
    internal bool Common { get; init; }
}

internal static partial class OrgNames
{
    private static readonly HashSet<string> Small = ["le", "la", "les", "l", "de", "du", "des", "d", "et", "a", "au", "aux"];
    private static readonly Dictionary<string, string> Short = new()
    {
        ["st"] = "saint", ["ste"] = "sainte", ["cie"] = "compagnie", ["ets"] = "etablissement", ["etablissements"] = "etablissement",
        ["assoc"] = "association", ["asso"] = "association", ["ass"] = "association", ["dept"] = "departement", ["univ"] = "universite"
    };
    private const string FormWords = @"S\.?A\.?S\.?U|S\.?A\.?S|S\.?A\.?R\.?L|S\.?A|S\.?C\.?I|S\.?N\.?C|E\.?U\.?R\.?L|S\.?C\.?P|S\.?E\.?L\.?A\.?R\.?L"
        + @"|SELAS|SCCV|SCEA|GAEC|EARL|SCOP|SCIC|SAEML|SAEM|SEML|SEM|SPLA|SPL|EPIC|GIE|GIP|asso?c?\.?"
        + "|société anonyme|société par actions simplifiée|société à responsabilité limitée|société civile immobilière|société en nom collectif"
        + "|société d['’]économie mixte|société publique locale|société européenne|société|association";

    internal static OrgName Read(string label)
    {
        var text = Dotted().Replace(label.Trim(' ', '-', '.', ';', ',', ':'), m => m.Value.Replace(".", "").Replace(" ", ""));
        string? role = null, acronym = null, place = null, form = null;
        text = Cut(text, RoleFirst(), m => role = m.Groups["role"].Value);
        text = Cut(text, RoleLast(), m => role ??= m.Groups["role"].Value);
        text = Cut(text, PlaceLast(), m => place = Names.Label(m.Groups["place"].Value));
        text = Cut(text, Board(), _ => role ??= "conseil d'administration");
        text = Cut(text, AcronymAside(), m => acronym = Names.Label(m.Groups["acronym"].Value).Replace(" ", ""));
        // Après un tiret, un mot en capitales n'est un sigle que s'il abrège le reste : « UA - IAE » reste entier.
        text = Cut(text, AcronymBeside(), m => acronym ??= Names.Label(m.Groups["acronym"].Value).Replace(" ", ""),
            (m, rest) => IsAcronym(Names.Label(m.Groups["acronym"].Value).Replace(" ", ""), Words(rest)));
        var whole = Words(text);
        text = Cut(text, FormFirst(), m => form = Family(m.Groups["form"].Value));
        text = Cut(text, FormLast(), m => form ??= Family(m.Groups["form"].Value));
        return new(Words(text), form, acronym, place, role) { Long = whole };
    }

    // Une forme écrite et une nature juridique SIRENE se contredisent-elles ? Une coopérative peut avoir plusieurs natures.
    internal static bool Fits(string? form, string? nature) => nature is null || form switch
    {
        "sas" or "selas" => nature.StartsWith("57", StringComparison.Ordinal),
        "sarl" or "selarl" => nature.StartsWith("54", StringComparison.Ordinal),
        "sa" or "sem" or "spl" => nature[..2] is "55" or "56",
        "se" => nature.StartsWith("58", StringComparison.Ordinal),
        "sci" => nature.StartsWith("65", StringComparison.Ordinal),
        "snc" => nature.StartsWith("52", StringComparison.Ordinal),
        "association" => nature.StartsWith("92", StringComparison.Ordinal),
        "gip" => nature.StartsWith("74", StringComparison.Ordinal),
        "epic" => nature.StartsWith("41", StringComparison.Ordinal),
        "gie" => nature.StartsWith("62", StringComparison.Ordinal),
        _ => true
    };

    // Un mot tout en capitales ne dit rien.
    internal static HashSet<string> CommonWords(IEnumerable<(OrgName Name, string Label)> acts) => [.. acts.Where(a => !a.Name.Key.Contains(' ') && a.Label.Any(char.IsLower))
        .GroupBy(a => a.Name.Key, a => a.Label.Any(char.IsUpper)).Where(g => g.Count(proper => !proper) > g.Count(proper => proper)).Select(g => g.Key)];

    // Les sigles que les libellés expliquent eux-mêmes : « Agence française de développement (AFD) ». Un sigle à deux sens n'en a aucun.
    internal static IReadOnlyDictionary<string, string> Acronyms(IEnumerable<OrgName> names) =>
        names.Where(n => n.Explains).GroupBy(n => n.Acronym!, n => n.Key)
            .Where(g => g.Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    // Les lettres du sigle suivent les initiales, du premier au dernier mot : « sncf » et « societe nationale chemins fer francais ».
    // « AREC » n'abrège pas « agence regionale energie climat ile france » : ailleurs, le même sigle désigne une autre région.
    internal static bool IsAcronym(string acronym, string key)
    {
        var initials = string.Concat(key.Split(' ').Select(w => w[0]));
        if (acronym.Length < 2 || initials.Length < acronym.Length || initials[0] != acronym[0] || initials[^1] != acronym[^1])
            return false;
        var found = 0;
        foreach (var initial in initials)
            if (found < acronym.Length && initial == acronym[found])
                found++;
        return found == acronym.Length;
    }

    // Un même service, renommé : la moitié des mots au moins demeure. « Couverture maladie » et « Accès aux soins » n'en ont pas assez.
    // Un service peut porter le SIREN d'un autre : il n'a l'histoire de cette personne morale que s'il porte un nom proche de l'un des siens.
    internal static bool Shares(IEnumerable<string> writings, IEnumerable<string> history) =>
        writings.Select(Read).ToArray() is var own && history.Distinct().Select(Read).Any(past => own.Any(name => Alike(name, past)));

    internal static bool Alike(OrgName first, OrgName second)
    {
        var (a, b) = (Words(first), Words(second));
        return first.Key == second.Key || 2 * a.Intersect(b).Count() >= a.Union(b).Count();

        static HashSet<string> Words(OrgName name) => [.. name.Key.Split(' ').Select(w => w.TrimEnd('s', 'x')).Select(w => w.Length > 7 ? w[..7] : w)];
    }

    // Retire un morceau, sauf s'il ne reste plus rien à comparer.
    private static string Cut(string text, Regex part, Action<Match> keep, Func<Match, string, bool>? when = null)
    {
        if (part.Match(text) is not { Success: true } match)
            return text;
        var rest = text.Remove(match.Index, match.Length).Trim(' ', '-', ',', ':', '/');
        if (Words(rest) == "" || when?.Invoke(match, rest) == false)
            return text;
        keep(match);
        return rest;
    }

    // « Mairie de Cabestany » et « Ville de Cabestany » : la commune de Cabestany.
    internal static string Words(string text) => TownHall().Replace(Plain(text), "commune ");

    private static string Plain(string text) => string.Join(' ', Spelled().Replace(Names.Label(text), m => m.Value.Replace(" ", "")).Split(' ')
        .Where(w => w.Length > 0 && !Small.Contains(w)).Select(w => Short.GetValueOrDefault(w, w)));

    private static string? Family(string form) => Names.Label(form).Replace(" ", "") switch
    {
        "societe" => null,
        "ass" or "asso" or "assoc" => "association",
        "societeanonyme" => "sa",
        "societeparactionssimplifiee" or "sasu" => "sas",
        "societearesponsabilitelimitee" or "eurl" => "sarl",
        "societecivileimmobiliere" => "sci",
        "societeennomcollectif" => "snc",
        "societedeconomiemixte" or "seml" or "saem" or "saeml" => "sem",
        "societepubliquelocale" or "spla" => "spl",
        "societeeuropeenne" => "se",
        var other => other
    };

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"(?<![\p{L}\d.])\p{Lu}\.(?: ?\p{Lu}\.)+(?: ?\p{Lu}(?![\p{L}\d]))?")]
    private static partial Regex Dotted();

    [GeneratedRegex(@"\A(?:mairie|ville|municipalite)(?: commune| ville)? (?=\w)")]
    private static partial Regex TownHall();

    // « S D I S » : un sigle épelé.
    [GeneratedRegex(@"\b(?:\p{L} ){2,}\p{L}\b")]
    private static partial Regex Spelled();

    private const string Roles = @"(?<role>(?:vice[- ]?)?présidente?(?:[- ]directeur général|[- ]directrice générale)?|membre|(?:co-?)?g[ée]rante?|administrat(?:eur|rice)"
        + "|direct(?:eur|rice)(?: général| générale)?|salariée?|retraitée?|représentante?|associée?|consultante?|enseignante?)";

    // Après le poste, il faut un mot de liaison, une forme juridique ou un nom en capitales : « Gérant salarié » reste entier.
    [GeneratedRegex(@"\A(?i:" + Roles + @")(?i:\s+(?:du conseil d['’ ]administration|du bureau|du CA|au CA))?"
        + @"(?i:\s*[-:.,]\s*|\s+(?:de l['’ ]|de la\s|du\s|des\s|d['’]|de\s|au sein d\S+\s|au\s|aux\s|à la\s|à l['’]|chez\s)\s*"
        + @"|\s+(?=(?:sarl|sas|sasu|sa|sem|spl|sci|eurl|gip|association|société)\b)|(?-i:\s+(?=\p{Lu}{2})))", RegexOptions.CultureInvariant)]
    private static partial Regex RoleFirst();

    [GeneratedRegex(@"\s*[-,/:]\s*" + Roles + @"(?:\s*\([^)]*\))?\s*\z", Loose)]
    private static partial Regex RoleLast();

    [GeneratedRegex(@"\s*\((?<place>\d{2,3}|2[ABab]|(?!Association\)|Comex\))\p{Lu}[\p{Ll}’'-]+(?:[ -]\p{L}[\p{Ll}’'-]+)*)\)\s*\z")]
    private static partial Regex PlaceLast();

    // Le conseil d'un organisme n'est pas un autre organisme.
    [GeneratedRegex(@"\Aconseil d['’ ]administration (?:de l['’ ]|de la |du |des |d['’]|de )|\s*[-,(]\s*(?:CA|conseil d['’ ]administration)\)?\s*\z", Loose)]
    private static partial Regex Board();

    // « Commission départementale de coopération intercommunale (CDCI) ».
    [GeneratedRegex(@"\s*\((?<acronym>\p{Lu}[\p{Lu}\d&-]{1,9})\)")]
    private static partial Regex AcronymAside();

    // « Compagnie nationale du Rhône - CNR » ou « AFD - Agence française de développement ».
    [GeneratedRegex(@"\s*[-–]\s*(?<acronym>\p{Lu}[\p{Lu}\d&]{1,9})\z|\A(?<acronym>\p{Lu}[\p{Lu}\d&]{1,9})\s*[-–:]\s*(?=\p{L}+\s)")]
    private static partial Regex AcronymBeside();

    [GeneratedRegex(@"\A(?<form>" + FormWords + @")(?![\p{L}\d&'’-])\.?", Loose)]
    private static partial Regex FormFirst();

    // « SE », société européenne : en capitales et à la fin seulement, car « se » est aussi un mot.
    [GeneratedRegex(@"(?<![\p{L}\d&'’-])\(?(?<form>" + FormWords + @"|(?-i:S\.?E))\.?\)?\z", Loose)]
    private static partial Regex FormLast();
}
