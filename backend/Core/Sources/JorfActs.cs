using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Core.Reading;
using Npgsql;

namespace Demotrack.Core.Sources;

// Quels articles du Journal officiel nomment quelqu'un à un poste, ou l'en retirent. Aucune liste de fonctions :
// une personne nommée et une mesure qui la concerne suffisent. Le doute garde l'article.
internal static partial class JorfActs
{
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    internal static bool NamesSomeone(string? nature, string title, IReadOnlyList<string> lines)
    {
        if (nature is not ("ARRETE" or "DECRET" or "DECISION") || ExcludedTitle().IsMatch(title)
            || OfficeTitle().IsMatch(title) && !BodyTitle().IsMatch(title) || lines.Any(l => Honour().IsMatch(l) || Kin().IsMatch(l)))
            return false;
        // « Le directeur est nommé par arrêté » : une règle, sans personne.
        return CitesSomeone(title, lines) && (MeasureTitle().IsMatch(title) || lines.Any(l => Measure().IsMatch(l)));
    }

    // Vaut pour un article ou pour un morceau : le milieu d'une longue décision ne nomme souvent personne.
    // Quand le titre dit la mesure, les lignes peuvent ne contenir que des noms, ou corriger un acte précédent.
    internal static bool CitesSomeone(string title, IEnumerable<string> lines) => MeasureTitle().IsMatch(title)
        ? lines.Any(l => Someone().IsMatch(l) || FullName().IsMatch(l) || IsOnlyAName(l) || Correction().IsMatch(l)) : lines.Any(l => Someone().IsMatch(l));

    // Une liste en tableau : le nom seul sur sa ligne, puis l'administration et la ville sur les suivantes.
    internal static bool IsOnlyAName(string line) => OnlyAName().IsMatch(line);

    // Où en est la lecture, par année de publication, et ce qu'elle a coûté.
    internal static async Task<string> WorkloadAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var years = (await db.QueryAsync<(string Year, long Articles, long Read, long Unreadable)>(new CommandDefinition("""
            SELECT right(key, 4), (sum(value::bigint) FILTER (WHERE starts_with(key, @Label)))::bigint, coalesce(sum(value::bigint) FILTER (WHERE starts_with(key, @Read)), 0)::bigint,
                coalesce(sum(value::bigint) FILTER (WHERE starts_with(key, @Unreadable)), 0)::bigint
            FROM core.document, jsonb_each_text(reading) WHERE source = 'jorf' AND key ~ ' : \d{4}$' GROUP BY 1 ORDER BY 1
            """, new { ToRead.Label, ToRead.Read, ToRead.Unreadable }, cancellationToken: token))).ToArray();
        var (cost, waiting) = await db.QuerySingleAsync<(decimal, long)>(new CommandDefinition(
            "SELECT coalesce(sum(cost_usd), 0), count(*) FILTER (WHERE state = 'envoyé') FROM core.llm_answer WHERE prompt_version = @Version", new { JorfReading.Version }, cancellationToken: token));
        var text = new StringBuilder($"Journal officiel : articles\n  {"année",-6}{"à lire",10}{"lus",10}{"illisibles",12}{"restants",10}\n");
        foreach (var (year, articles, read, unreadable) in years.Append(("total", years.Sum(y => y.Articles), years.Sum(y => y.Read), years.Sum(y => y.Unreadable))))
            text.AppendLine(CultureInfo.GetCultureInfo("fr-FR"), $"  {year,-6}{articles,10:N0}{read,10:N0}{unreadable,12:N0}{articles - read - unreadable,10:N0}");
        return text.AppendLine(CultureInfo.GetCultureInfo("fr-FR"), $"Dépense : {cost:N2} $, réservations comprises. {waiting:N0} question(s) en attente de réponse.").ToString();
    }

    // « Mme Anne MARTIN », « M. de La Tour », « M. le général d'armée Christian MARTIN », « MARTIN (Anne) ».
    [GeneratedRegex(@"\b(?:MM?\.|Mmes?|Mlles?|Madame|Monsieur|Mesdames|Messieurs|[Dd]octeur|[Pp]rofesseur|[Gg]énéral|[Cc]olonel|[Cc]ommandant|[Cc]apitaine)\s+(?:\p{Ll}[\p{L}\-]*\s+|\p{Ll}+['’]\s*){0,6}\p{Lu}|\p{Lu}[\p{L}'’\-]+ ?\(\p{Lu}\p{L}+", Options)]
    private static partial Regex Someone();

    // Sans civilité : « Directeur du cabinet : Marion Audoly », « le commissaire divisionnaire Marion Audoly »,
    // ou un nom en capitales, seul dans la case d'un tableau.
    [GeneratedRegex(@"\b\p{Lu}\p{Ll}+(?:-\p{Lu}\p{Ll}+)? (?:(?:de|du|des|le|la) |d['’])*\p{Lu}[\p{L}'’\-]+|\A\p{Lu}[\p{Lu}'’ \-]{2,}\z", Options)]
    private static partial Regex FullName();

    // « ACKER Manon », « Manon ACKER », « Mme ACKER (Manon) ».
    [GeneratedRegex(@"\A(?:(?:MM?\.|Mmes?|Mlles?) )?(?:" + Family + @" (?:\(" + Given + @"\)|" + Given + ")|" + Given + " " + Family + @")\W*\z", Options)]
    private static partial Regex OnlyAName();

    private const string Family = @"\p{Lu}[\p{Lu}'’\-]+(?: \p{Lu}[\p{Lu}'’\-]*)*";
    private const string Given = @"\p{Lu}\p{Ll}[\p{L}'’\-]*(?:,? \p{Lu}\p{Ll}[\p{L}'’\-]*){0,4}";

    [GeneratedRegex(@"\bau lieu d|\b(?:est|sont) (?:remplacé|complété)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Correction();

    [GeneratedRegex(@"\b(?:nominations?|cessations? de fonctions|fins? de fonctions|affectations?|détachements?|réintégrations?|promotions?|titularisations?|admissions? à la retraite|désignations?|délégations? dans les fonctions|fin de délégation|maintien|renouvellement|mutations?|intégrations?|élections?|radiations?|démissions?|mises? en disponibilité|mises? à (?:la )?disposition|attributions? de fonctions|prolongation d['’]activité|situation administrative|composition d|chargée? de|intérim)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex MeasureTitle();

    [GeneratedRegex(@"\bnomm[ée]e?s?\b|\bnomination|\bmis fin\b|\bdécharg|\bcess(?:e|ent|ation)\b.*\bfonctions|\baffecté|\bdétach|\bréintégr|\bpromue?s?\b|\btitularis|\bretraite\b|\bdésign|\bdéléguée?s? dans\b|\bdélégation\b.*\bfonctions|\brenouvel|\bmaintenue?s?\b|\bmutée?s?\b|\bintégrée?s?\b|\bélue?s?\b|\bradiée?s?\b|\bdémission|\bcomposition\b|\bcomposée?\b|\bchargée?s? (?:de|du|d['’])|\bplacée?s? (?:en|auprès)|\bmise?s? (?:à (?:la )?|en )dispo|\binscrite?s? (?:sur|au) (?:la |le )?(?:liste|tableau)|\bmembres?\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Measure();

    // Naturalisations, décorations et offices ; puis ce qui cite des gens sans mesure sur leur poste.
    // « Nomination du grand chancelier de la Légion d'honneur » est un poste ; « dans l'ordre de la Légion d'honneur », non.
    [GeneratedRegex(@"\b(?:naturalis|réintégration dans la nationalité|libération des liens d['’]allégeance|francisation|changements? de noms?\b|dans (?:l['’]ordre|la Légion)|dans les Palmes|dignité de|citation à l['’]ordre|honorariat|officiers? publics?|délégations? de signature|autorisées? à exercer|L\.\s*562\s*-|Natura 2000)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex ExcludedTitle();

    [GeneratedRegex(@"\b(?:médailles?|décorations?|notaires?|offices? (?:notari|d['’]huissier|de commissaire)|huissiers?|commissaires?-priseurs?|commissaires? de justice)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex OfficeTitle();

    // Une succession sans héritier donne les parents du défunt : des proches, et aucun poste.
    [GeneratedRegex(@",\s*(?:fils|fille) (?:de |d['’])|\bfiliation inconnue\b|\bde père et (?:de )?mère", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Kin();

    // Un « décret portant promotion » peut ne dire qu'à ses intertitres qu'il s'agit de décorations.
    [GeneratedRegex(@"\A\W*(?:au grade (?:de |d['’]\s?)(?:chevalier|officier|commandeur)|à la dignité de grand)[\w\s'’-]{0,20}\W*\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Honour();

    // Siéger à la commission des notaires est une fonction, tenir un office n'en est pas une ici.
    [GeneratedRegex(@"\b(?:commissions?|conseils?|comités?|jurys?|caisses?|instituts?|écoles?|cours?|chambres?)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex BodyTitle();
}
