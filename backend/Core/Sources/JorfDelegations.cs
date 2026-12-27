using System.Text.RegularExpressions;

namespace Demotrack.Core.Sources;

// Une personne à qui une délégation est donnée, ou qu'elle remplace : la qualité que le texte lui donne dit le poste qu'elle occupe ce jour-là.
internal sealed record Delegate(int Line, int At, string? Civility, string Given, string Family, string? Quality)
{
    // Le poste, sans le corps qui le précède : « administrateur de l'État, chef du bureau Y ». Vide quand le texte ne dit qu'un corps.
    internal string? Post => Quality is null ? null : JorfDelegations.PostIn(Quality);
}

// Les délégations de signature, lues sans LLM : « délégation est donnée à M. X, administrateur de l'État, chef du bureau Y, à l'effet de signer… ».
internal static partial class JorfDelegations
{
    private const int LongestQuality = 250;
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // « M. », « Mme la commissaire en chef de 1re classe ».
    private const string Civility = @"\b(?<civility>M\.|Mme|Mlle)\s+(?:(?:le\ |la\ |l['’])(?:[\p{Ll}\d][\p{L}\d\-]*(?:\s+|['’]\s*)){1,10})?";
    private const string Next = @"\b(?:MM\.|Mmes|Mlles)\s+|(?<=\b(?:MM\.|Mmes)\s[^.;:]*),?\ et\ ";
    private const string Word = @"\p{Lu}[\p{L}\p{M}'’\-]*";
    private const string Particle = @"(?:(?:de|du|des|la|le|van|von|der|den|el|ben)\s+|d['’]\s*)*";
    private const string Name = $@"(?<family>{Word}(?:\s+{Word})*)\s*\((?<given>{Word}(?:[\s,]+{Word})*)\)|(?<name>{Word}(?:\s+{Particle}{Word})+)";
    private const string Quality = @"\s+(?=\p{Ll})(?!(?:à|et|ou|la\ même|pour|dans|en\ cas|reçoi|(?:la\ (?:présente\ )?)?délégation|les?|ainsi\ que|qui|dont)\b)(?<quality>(?:«[^«»]*»|.)+?)";

    // Là où s'arrête la qualité : la personne suivante, ce que la délégation permet, ou la fin de la phrase.
    private const string End = """
        ,?\s+(?:(?:et|ou|ainsi\ qu['’e]),?\s*)?(?:(?:à|de)\s+)?(?:(?:M\.|MM\.|Mmes?|Mlles?)\s|\p{Lu}[\p{L}\-]+\s+\p{Lu}[\p{L}\-]+,)
        |,?\s+(?:et,?\ )?(?:en\ cas\ d|à\ l['’]effet|à\ effet|aux\ fins|reçoi(?:t|vent)|pour\ (?:signer|les?|la|l['’]|tou[ts]|ce|ses|son)\b|dans\ l[ae]s?\ limites?
          |sous\ l['’]autorité|(?:direct|hiérarchique)ement\ (?:placé|subordonné)|placée?\ (?:directement\ )?sous|dans\ le\ domaine|au\ titre\ d|au\ sein\ d
          |(?:la\ |cette\ )?délégation\ (?:de\ signature|de\ pouvoir|est|qui|permanente)|ont\b|en\ vue\ d|(?:et\ |ou\ )?ainsi\ qu|affectée?s?\b
          |à\ (?:compter|partir)\ d|(?:est|sont)\ (?:autorisé|habilité|désigné|donné|chargé)|a\ délégation|à\ signer|de\ signer|au\ nom\ d|tous?\ (?:les\ )?(?:actes|documents)|toutes?\ )
        |\s*[;:»]|\.(?:\s|\z)|\s*\z
        """;

    // Un poste a un intitulé de responsable. « Chef d'escadron », « directeur pénitentiaire » ou « adjoint administratif » sont des grades.
    private const string Charged = @"(?:chargée?\ (?:des\ fonctions\ |de\ l['’]intérim\ )?(?:de\ |du\ |d['’])(?:la\ )?)?";
    private const string Chief = """
        (?:sous-)?chef(?:fe)?\b(?!-|\ d['’]esc|\ de\ bataillon|\ des\ services\ (?:techniques|pénitentiaires|fiscaux|du\ Trésor)
          |\ de\ service(?:\ (?:administratif|pénitentiaire)|,|\z)|\ de\ mission\ (?:de\ l|des|du)|\ d['’]établissement)
        """;
    private const string Director = """
        (?:sous-|vice-)?(?:directeur|directrice)\b(?!\ (?:pénitentiaire|(?:(?:divisionnaire|départementale?|régionale?|principale?)\ )?des\ (?:impôts|douanes|services\ (?:douaniers|déconcentrés))
          |(?:départementale?|divisionnaire)\ du\ Trésor|divisionnaire\b|des?\ (?:services?\ )?(?:pénitentiaires?|soins|recherche)|d['’]hôpital|des\ services\ de\ (?:la\ protection|greffe)|principal\ des\ services))
        """;
    private const string Other = """
        adjointe?\ (?:à|au|aux|du|de|d['’](?!admin))|responsable\b|secrétaire\ générale?\b|délégué\w*\b|(?:vice-)?présidente?\b|commandante?\ (?:de(?!\ police)|du|d['’])
        |conseill(?:er|ère)\ (?:auprès|du\ (?:ministre|président|directeur))|coordonna(?:teur|trice)\b|chargée?\ de\ mission\b
        """;

    internal static bool Is(string title) => Delegation().IsMatch(title);

    // « Décision du 4 mai 2022 portant délégation de signature (direction du numérique) » : le service dont les agents signent.
    internal static string? Service(string title) => Scope().Match(title) is { Success: true } scope ? Part().Split(scope.Groups["service"].Value)[0].Trim(' ', ',') : null;

    internal static string? PostIn(string quality) => Post().Match(quality) is { Success: true } post ? Dangling().Replace(quality[post.Groups["post"].Index..], "") : null;

    internal static IEnumerable<Delegate> Read(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            // Une ligne qui modifie un texte cite aussi ceux qu'elle retire.
            if (Amending().IsMatch(lines[i]))
                continue;
            foreach (Match match in Holder().Matches(lines[i]))
                if (match.Groups["quality"].Value.Trim(' ', ',') is { Length: > 2 and <= LongestQuality } quality && !Several().IsMatch(quality))
                {
                    // « M. MARTIN (Paul) » ou « M. Paul MARTIN ».
                    var (given, family) = match.Groups["family"] is { Success: true } last
                        ? (match.Groups["given"].Value, last.Value)
                        : Jorf.Split(Spaces().Replace(match.Groups["name"].Value, " "));
                    var civility = match.Groups["civility"] is { Success: true } said ? said.Value : null;
                    yield return new(i, match.Groups["person"].Index, civility, given, family, quality);
                }
        }
    }

    [GeneratedRegex(@"\bdélégations? (?:permanentes? )?(?:de (?:la )?(?:signature|pouvoirs?)|du pouvoir)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Delegation();

    [GeneratedRegex(@"\((?<service>[^();]{4,200})[^()]*\)\s*\z", Options)]
    private static partial Regex Scope();

    [GeneratedRegex(@"\b(?:les mots|le mot|la mention|les mentions|au lieu d|est abrogée?|sont abrogée?s|(?:est|sont) (?:supprimé|remplacé|retiré)e?s?|il est mis fin)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Amending();

    // « M. le général Jean X, chef… ». Dans « MM. X, chef…, et Y, chef… », le second n'a pas de civilité.
    [GeneratedRegex($"(?:{Civility}|{Next})(?<person>{Name}),{Quality}(?={End})", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Holder();

    // « direction générale A, direction B - marchés publics » : A.
    [GeneratedRegex(@"\s+[-–—]\s+|,\s*(?=(?:sous-)?direction\b|service\b|bureau\b|département\b|secrétariat\b|cabinet\b)", Options)]
    private static partial Regex Part();

    [GeneratedRegex($@"(?:\A|,\ |\bet\ )(?<post>{Charged}(?:{Chief}|{Director}|{Other}))", Options | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Post();

    // Ce que la coupure laisse en l'air : « directeur du personnel, et de ».
    [GeneratedRegex(@"[\s,]+(?:(?:et|ou|de|du|des|la|le|les|à|au|pour|M|dont)[\s,]*)+\z", Options)]
    private static partial Regex Dangling();

    [GeneratedRegex(@"\s+", Options)]
    private static partial Regex Spaces();

    // « adjoints au chef de bureau » : une qualité commune à plusieurs personnes ne dit pas le poste de chacune.
    [GeneratedRegex(@"\A(?:respectivement|tous|toutes|\p{Ll}[\p{L}\-]*s(?!-))\b", Options)]
    private static partial Regex Several();
}
