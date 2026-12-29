using System.Text.RegularExpressions;
using System.Xml.Linq;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Un ministre signe lui-même la composition de son cabinet : sa signature dit auprès de qui chaque conseiller travaille.
// Le Journal officiel la donne dans la fiche du texte, pas dans ses articles.
internal static partial class JorfCabinet
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // Le texte et son signataire, si c'est un arrêté de cabinet signé d'une seule personne.
    internal static (string Text, PersonMention Minister)? Signature(XElement version)
    {
        var id = version.Element("META")?.Element("META_COMMUN")?.Element("ID")?.Value;
        var title = version.Descendants("TITREFULL").FirstOrDefault()?.Value is { } full ? Spaces().Replace(full, " ").Trim() : null;
        if (id is null || title is null || Office(title) is not { } office || version.Element("SIGNATAIRES") is not { } signed)
            return null;
        var text = Spaces().Replace(string.Join(' ', signed.DescendantNodes().OfType<XText>().Select(t => t.Value)), " ").Trim();
        if (Signed().Match(text) is not { Success: true } match)
            return null;
        var (given, family) = Jorf.Split(match.Groups["name"].Value);
        return (id, new(id, $"{id}, signataires", $"{title}. {text}", match.Groups["name"].Value, given, family) { Attributes = Held(office, Field("MINISTERE"), Field("NOR")) });

        string? Field(string name) => version.Descendants(name).FirstOrDefault()?.Value.Trim() is { Length: > 0 } value ? value : null;
    }

    // La fonction tenue le jour de la signature, et le ministère dont elle porte le nom.
    // Beaucoup de titres disent seulement « cabinet du ministre » : la fiche du texte dit alors de quel ministère il vient. Son numéro NOR commence par le code du ministère.
    private static Dictionary<string, string> Held(string office, string? ministry, string? nor)
    {
        var held = new Dictionary<string, string>();
        // « Ministre » seul ne dit pas lequel.
        if (office.Contains(' ', StringComparison.Ordinal))
            (held["qualité"], held[Build.Candidate.HeldOffice]) = (office, office);
        if ((JorfPowers.Portfolio(office) ?? ministry) is { } place)
            held[Build.Candidate.HeldAt] = place;
        if (nor is { Length: 12 })
            held["ministère"] = nor[..3];
        return held;
    }

    // Le membre du Gouvernement dont l'arrêté compose le cabinet : « ministre de l'intérieur ». Rien pour le cabinet d'un préfet.
    internal static string? Office(string title) => Title().Match(title) is { Success: true } match ? match.Groups["office"].Value : null;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\AArrêté .*\b(?:au|du) cabinet (?:du |de la |de l['’])(?<office>(?:ministre|Premi(?:er|ère) ministre|Président de la République|garde des sceaux|secrétaire d['’][EÉ]tat|haut(?:e)?-commissaire (?:à|aux|au)) ?.*)\z", Options)]
    private static partial Regex Title();

    [GeneratedRegex(@"\AFait [^.]*?\b\d{4}\s*\.?\s+(?<name>\p{Lu}[\p{L}'’\-]+(?: (?:de|du|des|d['’]|la|le))*(?: \p{Lu}[\p{L}'’\-]+(?: (?:de|du|des|la|le)(?= ))*){1,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Signed();
}
