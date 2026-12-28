using System.Text.RegularExpressions;

namespace Demotrack.Core.Sources;

// Le Journal officiel donne parfois l'adresse d'une personne : titulaire d'une licence, expert, commissaire aux comptes.
// Elle est retirée des extraits, avec celle des organismes : rien dans le texte ne les distingue sûrement.
internal static partial class Addresses
{
    private const string Word = @"(?!(?i:cedex))\p{Lu}[\p{L}'’\-]*";
    private const string Town = @"(?:(?:[Ll]e |[Ll]a |[Ll]es |[Ll]['’])?" + Word + @"(?:[ ](?:(?:de |du |des |d['’]|la |le |les |sur |en |sous |aux? )*" + Word + @"))*)(?:\s+(?i:cedex)(?:\s+\d+)?)?";
    private const string Way = "rue|avenue|av\\.|boulevard|bd|place|quai|allées?|impasse|chemin|route|villa|cours|square|passage|faubourg|cité|sentier|voie|esplanade|résidence|lotissement|hameau|promenade|mail|clos|ruelle|venelle|rond-point|domaine|parvis|montée|traverse|chaussée|galerie|cour|lieu-?dit";

    // « 12 bis, rue de l'Essai ». Avec une majuscule et sans virgule, « 1208 Villa (Paul) » est le rang d'une personne dans une liste.
    private const string Street = @"\b\d{1,4}(?:\s*(?:,|-|et|à|/)\s*\d{1,4})?\s*(?:bis|ter|quater|[A-F])?(?:\s*,?\s*(?:" + Way + @")|\s*,\s*(?i:" + Way + @")|(?<=,\s*[\d\s-]+)(?i:" + Way + @")(?=\s+\p{L}[^;:()\n]*(?:[;:\n]|\z)))(?!\w)(?:[^,;:()\n.]|(?<=\b(?:\p{Lu}|St|Dr|Gén))\.){0,70}?(?=\s*[,;:()\n»]|\.(?![-\p{L}])|\s+\d{5}\b|\s+(?:à|au)\s|\s*\z)";
    private const string Place = @"(?:\s*,?\s*(?:B\.?P\.?|C\.?S\.?)\s*(?:n°\s*)?\d+)?(?:\s*,?\s*(?:à\s+)?(?:[FD]-)?\d{5}\s+" + Town + @"|\s*,?\s*à\s+" + Town + @"(?:\s*\([^)]{2,40}\))?|\s*,\s*" + Town + @"\s*\(\d{2,5}\)|\s*\(\d{5}\))?";
    // « Paul Fictif, L'Essai - 01590 Ville » : le code postal et la ville, avec le lieu-dit qui les précède.
    private const string Post = @"(?:,\s*[^,;:()\n]{1,50}?)?[\s.–-]*\b(?:0[1-9]|[1-8]\d|9[0-8])\d{3}\s+(?=[\p{L}'’ -]{3})" + Town + @"(?=\s*(?:[,;.»]|\z))";
    private const string Living = @"\b(?i:(?:et\s+)?(?:demeurant|domicilié(?:\(?e\)?)?s?|résidant(?!\s+(?:en|au)\b)))(?:\s+(?:à|au|en|aux)\s+(?!cette\b)" + Town + @"(?:\s*\([^)]{2,40}\))?|(?=\s*,?\s*(?:au\s+)?\d))";

    internal static string Without(string text) => Written().Replace(text, "");

    // Une valeur lue dans la ligne. Une adresse y suit parfois un lieu-dit, que rien ne signale : la valeur entière est alors écartée.
    internal static string? Free(string? value) => value is null || Without($", {value}").Length < value.Length + 2 ? null : value;

    // Un organisme peut porter le nom d'une rue : « mission du 12, rue de l'Essai ». Seule une adresse nue n'en est pas un.
    internal static string? Named(string? label) => label is null || Without(label).Trim(' ', ',').Length == 0 ? null : label;

    [GeneratedRegex(@"\s*,?\s*(?:" + Living + @"(?:\s*,?\s*(?:au\s+)?" + Street + Place + @"|\s*,?\s*(?:au\s+)?\d{5}\s+" + Town + @")?|" + Street + Place + @"|,\s*(?:[FD]-)?\d{5}\s+" + Town + @"(?=\s*(?:[,;.()»>-]|\z))|" + Post + ")", RegexOptions.CultureInvariant)]
    private static partial Regex Written();
}
