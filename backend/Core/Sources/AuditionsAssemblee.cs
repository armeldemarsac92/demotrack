using System.Net;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Une personne entendue. First : elle ouvre un groupe, « , de M. X, président, et Mme Y ». Shared : l'organisme est celui d'une autre personne du groupe.
internal sealed record Heard(int Line, string? Civility, string Given, string Family, string? Quality, string? Organization, bool First, bool Shared);

// Une audition ou une table ronde : la ligne qui l'annonce, et les personnes nommées dessous.
internal sealed record Hearing(int Line, string Title, List<Heard> People);

// Les personnes entendues par une commission, lues dans l'ordre du jour sans LLM : « Audition de Mme X, directrice générale de l'Agence Y ».
internal static partial class AuditionsAssemblee
{
    internal const string Kind = "audition", Witness = "entendu", Represented = "représenté", Folder = "dossier";
    private const int LongestTitle = 400, LongestExcerpt = 600, LongestQuality = 300;
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    internal static IEnumerable<Row> Write(Activity meeting, string[] lines, Func<string, string?> folder)
    {
        lines = [.. lines.SelectMany(Parts)];
        var (heard, order) = (new HashSet<string>(), 0);
        foreach (var hearing in Read(lines))
        {
            // L'ordre du jour est parfois écrit deux fois. Une personne n'est entendue qu'une fois par réunion.
            // Sans fonction ni organisme, c'est souvent une victime ou un proche : son nom n'est pas repris.
            var people = hearing.People.Where(p => (p.Quality ?? p.Organization) is not null && !(p.Quality is { } held && Private().IsMatch(held)) && heard.Add(Names.Label($"{p.Given} {p.Family}"))).ToArray();
            if (people.Length == 0)
                continue;
            // Sa place dans la réunion : un titre corrigé dans une nouvelle édition remplace le précédent.
            var key = $"{meeting.Key}:audition {++order}";
            var activity = new Activity(key, meeting.Locator, Around(string.Join(" ; ", lines[hearing.Line..(people.Max(p => p.Line) + 1)]), 0), Kind, hearing.Title)
            {
                Starts = meeting.Starts, Parent = meeting,
                Details = Known((Folder, people.Select(p => folder(p.Family)).FirstOrDefault(f => f is not null)),
                    ("page", meeting.Details.GetValueOrDefault(ReunionsAssemblee.Minutes) is { } minutes ? $"https://www.assemblee-nationale.fr/dyn/opendata/{minutes}.html" : null))
            };
            yield return activity;
            foreach (var person in people)
                foreach (var row in Write(activity, lines[person.Line], person, Witness))
                    yield return row;
        }
    }

    // Les personnes nommées dans une ligne qui n'annonce pas d'audition. Sans fonction, ou à titre privé, elles ne sont pas reprises.
    internal static IEnumerable<Heard> People(string line)
    {
        var people = Person().Matches(line);
        return Share([.. people.SelectMany((p, n) => Named(line, 0, p, n + 1 < people.Count ? people[n + 1].Index : line.Length, null))]).Where(p => p.Quality is { } held && !Private().IsMatch(held));
    }

    internal static IEnumerable<Row> Write(Activity hearing, string line, Heard person, string role)
    {
        var name = $"{person.Given} {person.Family}";
        var key = $"{hearing.Key}:{Ids.From(Names.Label(name)):N}";
        var excerpt = Around(line, line.IndexOf(person.Family, StringComparison.Ordinal));
        var mention = new PersonMention(key, hearing.Locator, excerpt, name, person.Given, person.Family) { Civility = person.Civility, Attributes = Known(("qualité", person.Quality)) };
        yield return mention;
        yield return new Participation(key, hearing.Locator, excerpt, hearing, role) { Person = mention, Value = person.Quality };
        // La fonction de ministre dit le ministère. Une fonction passée ne dit pas qui la personne représente.
        var label = person.Organization ?? JorfPowers.Portfolio(person.Quality);
        if (label is null || person.Quality is { } held && Past().IsMatch(held))
            yield break;
        var organization = new OrgMention(key, hearing.Locator, excerpt, label) { Attributes = Known((Organizations.Guessed, person.Shared || person.Organization is null ? "fonction" : null)) };
        yield return organization;
        yield return new Participation($"{key}:organisme", hearing.Locator, excerpt, hearing, Represented) { Org = organization, Value = name };
        if (person.Quality is not { } quality)
            yield break;
        // La fonction vaut pour ce jour-là : elle n'a ni début ni fin.
        yield return new Claim(key, hearing.Locator, excerpt, "fonction")
        {
            Person = mention, Org = organization, Title = quality,
            Attributes = Known(("mesure", hearing.Kind), ("acte", hearing.Title), ("signé_le", hearing.Starts?.Value?.ToString("yyyy-MM-dd")), ("page", hearing.Details.GetValueOrDefault("page")))
        };
    }

    // Une ligne réunit parfois toute une liste : « …, président ;- Mme X », « HexafretM. Y », « directeur– Mairie de Z ».
    internal static IEnumerable<string> Parts(string line) =>
        Bullet().Split(Glued().Replace(Spaces().Replace(WebUtility.HtmlDecode(line), " "), " – ")).Select(p => p.Trim(' ', '·', '•')).Where(p => p.Length > 0);

    internal static IEnumerable<Hearing> Read(string[] lines)
    {
        var found = new List<Hearing>();
        Hearing? hearing = null;
        string? group = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var (announced, work, people) = (Announcing().Match(line), Work().Match(line), Person().Matches(line));
            var starts = announced.Success && !(work.Success && work.Index < announced.Index);
            // Un examen, une nomination ou un rapport ferme l'audition qui précède.
            if (!starts && work.Success && (people.Count == 0 || work.Index < people[0].Index))
                (hearing, group) = (null, null);
            var listed = !starts && !work.Success && Listed().IsMatch(line);
            if (starts || hearing is null && listed)
            {
                // « Audition de : » se lit avec la ligne suivante.
                var title = Unfinished().IsMatch(line) && i + 1 < lines.Length ? $"{line.TrimEnd(' ', ':')} {lines[i + 1]}" : line;
                (hearing, group) = (new(i, title.Length <= LongestTitle ? title.TrimEnd(' ', ':', ';', '.') : title[..title.LastIndexOf(' ', LongestTitle)] + " …", []), null);
                found.Add(hearing);
            }
            if (hearing is null || work.Success && !starts)
                continue;
            // « Centre national du livre : », puis une ligne par personne.
            if (people.Count == 0)
                group = (starts ? Of().Match(line) : Header().Match(line)) is { Success: true } header ? Trim(header.Groups["group"].Value) : group;
            else
            {
                // L'organisme annoncé vaut aussi pour les lignes suivantes, jusqu'au prochain.
                group = Announced(line[..people[0].Index]) ?? group;
                hearing.People.AddRange(Share([.. people.SelectMany((p, n) => Named(line, i, p, n + 1 < people.Count ? people[n + 1].Index : line.Length, group))]));
            }
        }
        return found;
    }

    private static IEnumerable<Heard> Named(string line, int at, Match match, int end, string? group)
    {
        var (before, rest) = (line[..match.Index], line[(match.Index + match.Length)..end]);
        // « (M. X, rapporteur) », « rapport de M. X » : un parlementaire au travail, pas une personne entendue.
        if (before.Count(c => c == '(') > before.Count(c => c == ')') || Working().IsMatch(before))
            yield break;
        // « Entretien de Mme X, présidente, avec M. Y » : la première reçoit.
        if (Hosting().IsMatch(before) && line.IndexOf(" avec ", match.Index, StringComparison.Ordinal) > 0)
            yield break;
        var quality = Stated(rest);
        if (quality is not null && Rapporteur().IsMatch(quality))
            yield break;
        var civility = match.Groups["civility"].Value switch { "M." or "MM." or "MM" or "Monsieur" or "Messieurs" => "M.", "" => null, _ => "Mme" };
        group = Announced(before) ?? group;
        // « MM. X, secrétaire général, Y, délégué, et Z, membre » : les suivants n'ont pas de civilité.
        var others = match.Groups["plural"].Success ? Next().Matches(rest).ToArray() : [];
        if (others.Length > 0)
            quality = Stated(rest[..others[0].Index]);
        foreach (var name in Between().Split(match.Groups["names"].Value))
            if (Write(name, quality) is { } person)
                yield return person;
        for (var i = 0; i < others.Length; i++)
            if (Write(others[i].Groups["name"].Value, Stated("," + rest[(others[i].Index + others[i].Length)..(i + 1 < others.Length ? others[i + 1].Index : rest.Length)])) is { } other)
                yield return other;

        Heard? Write(string name, string? held)
        {
            var (given, family) = Jorf.Split(name.Trim(' ', '.'));
            var organization = (held is null ? AfterName().Match(rest) is { Success: true } said ? Trim(said.Groups["group"].Value) : null : Organization(held)) ?? group;
            return family.Length == 0 ? null : new(at, civility, given, family, held, organization, Opening().IsMatch(before), false);
        }
    }

    // « Fédération X – Mme Y, présidente », « représentants de l'association X : Mme Y ».
    private static string? Announced(string before) =>
        (Of().Match(before) is { Success: true } of ? of : Prefix().Match(before)) is { Success: true } said && !Person().IsMatch(said.Groups["group"].Value) ? Trim(said.Groups["group"].Value) : null;

    // « M. X, président de l'association Y, et Mme Z, trésorière » : la trésorière vient aussi de l'association Y.
    // « Mme X et M. Y, membres de l'association Z » : la qualité commune est au pluriel.
    private static Heard[] Share(Heard[] people)
    {
        for (var i = people.Length - 2; i >= 0; i--)
            if (people[i].Quality is null && people[i + 1].Quality is { } common && Plural().IsMatch(common))
                people[i] = people[i] with { Quality = common, Organization = people[i].Organization ?? people[i + 1].Organization };
        for (var i = 0; i < people.Length; i++)
            if (people[i] is { Organization: null, Quality: { } quality } && Bare().IsMatch(quality))
                people[i] = people[i] with
                {
                    Organization = (i > 0 && !people[i].First ? people[i - 1].Organization : null) ?? people.Skip(i + 1).Take(1).FirstOrDefault(p => !p.First)?.Organization, Shared = true
                };
        return people;
    }

    internal static string? Stated(string rest)
    {
        var said = Quality().Match(rest);
        if (!said.Success)
            return null;
        var text = said.Groups["inside"] is { Success: true } inside ? inside.Value : rest[(said.Index + said.Length)..];
        text = said.Groups["inside"].Success ? text : text[..(End().Match(text) is { Success: true } end ? end.Index : text.Length)];
        return Dangling().Replace(text, "").Trim(' ', ',', '.', ';', '-', '–') is { Length: > 2 and <= LongestQuality } quality ? quality : null;
    }

    // L'organisme que nomme une fonction : « directrice des affaires publiques de Bouygues Telecom » : Bouygues Telecom.
    internal static string? Organization(string quality)
    {
        if (Elsewhere().IsMatch(quality))
            return null;
        var next = Another().Match(quality);
        var first = next.Success ? quality[..next.Index] : quality;
        foreach (Match link in Link().Matches(first))
            if (Body().IsMatch(first[(link.Index + link.Length)..]))
                return Trim(first[(link.Index + link.Length)..]);
        // « M. X, Inspection générale des affaires sociales ».
        if (Service().IsMatch(first))
            return Trim(first);
        if (!next.Success)
            return null;
        // « président et directeur de la publication de Mediapart », « maître de conférences, Laboratoire X de l'Université Y ».
        var after = quality[(next.Index + next.Length)..];
        return next.Value.Contains("et", StringComparison.Ordinal) || after.StartsWith("en ", StringComparison.Ordinal) ? Organization(after) : after.Split(',')[0] is var place && Service().IsMatch(place) ? Trim(place) : null;
    }

    private static string? Trim(string name)
    {
        name = Dangling().Replace(Articles().Replace(Parenthesis().Replace(name, ""), ""), "").Trim(' ', ',', '.', ';', ':', '-', '–', '«', '»');
        // « association », « cabinet » : un mot commun seul ne désigne personne.
        return name.Length is > 1 and <= 200 && (name.Contains(' ') || name.Any(char.IsUpper)) && !Role().IsMatch(name) && !Vague().IsMatch(name) && !Several().IsMatch(name) ? name : null;
    }

    private static string Around(string text, int at)
    {
        if (text.Length <= LongestExcerpt)
            return text;
        var start = Math.Clamp(at - LongestExcerpt / 4, 0, text.Length - LongestExcerpt);
        return (start > 0 ? "… " : "") + text[start..(start + LongestExcerpt)] + (start + LongestExcerpt < text.Length ? " …" : "");
    }

    private static Dictionary<string, string> Known(params (string Name, string? Value)[] values) =>
        values.Where(v => v.Value is not null).ToDictionary(v => v.Name, v => v.Value!);

    private const string Title = @"(?:(?<plural>MM\.?|Messieurs|Mmes\.?|Mesdames|Mlles\.?)|(?<single>M\.|Mme\.?|Mlle\.?|Monsieur|Madame))";
    private const string Word = @"(?:[dD]['’](?=\p{Lu}))?\p{Lu}[\p{L}\p{M}'’.\-]*";
    private const string Particle = @"(?:(?:de|du|des|la|le|van|von|der|den|di|da|dos|el|al|ben|bin|y|of|ten|ter|zu)\s+|[dl]['’])";
    private const string Office = @"(?:[Dd]irection|[Cc]onseil|[Pp]ôle|[Ss]ervice|[Mm]inistère|[Ss]yndicat|[Aa]ssociation|[Ff]édération|[Cc]entre|[Ii]nstitut|[Gg]roupe|[Cc]ollectif|[Uu]niversité)\b";
    private const string FullName = $@"{Word}(?:\s+(?:{Particle}(?!{Office})){{0,3}}{Word}){{1,5}}";
    // « M. le général de division (2S) X », « du professeur Y », « Maître Z ».
    private const string Rank = """
        (?:(?:le\s|la\s|l['’])?(?:[Mm]édecin[\s-]|[Cc]ommissaire[\s-]|[Vv]ice-|[Cc]ontre-|[Ll]ieutenante?-)?
        (?:[Pp]rofesseure?|[Gg]énérale?|[Aa]mirale?|[Cc]olonel(?:le)?|[Cc]ommandante?|[Cc]apitaine|[Ii]ngénieure?\sgénérale?|[Cc]ontrôleure?\sgénérale?|[Pp]réf[eè]te?|[Dd]octeure?|Pre?\.?|Dre?\.?|Me|[Mm]a[iî]tre|[Bb]âtonni(?:er|ère))
        (?:\s(?:de\s|du\s|des\s)?(?:[dl]['’])?(?:corps|division|brigade|première|classe|armées?|gendarmerie|aérienne?|escadre|vaisseau|frégate|corvette|armement|état-major)){0,5}(?:\s\((?:2[Ss]|CR|er)\))?)
        """;
    private const string RoleWord = """
        (?:(?:[Cc]o-?|[Vv]ice[\s-]|[Aa]ncien(?:ne)?\s|[Pp]remi(?:er|ère)s?\s|[Hh]aute?\s|[Ss]ous-)*(?:[Pp]résiden|[Dd]irect(?:eu|ric)|[Ss]ecrétaire|[Mm]inistre|[Cc]hef|[Cc]hief|[Cc]onseill|[Rr]esponsable|[Dd]élégué|[Mm]embre|[Aa]dministrat[er]|[Pp]rofesseur
        |[Aa]mbassad(?:eu|ri)|[Pp]orte-|[Cc]hargé|[Cc]oordinat(?:eu|ri)|[Ii]nspect(?:eu|ri)|[Cc]ommissaire|[Cc]ontrôleu|[Gg]ouverneu|[Mm]aire\b|[Pp]réf[eè]te?\b|[Ff]ondat(?:eu|ri)|[Gg]érant|[Aa]vocat|[Ee]xpert|[Mm]édecin|[Mm]édiat(?:eu|ri)|[Éé]conomiste
        |[Cc]hercheu|[Tt]résori|[Rr]eprésentant|[Rr]ect(?:eu|ri)|[Ff]onctionnaire|[Gg]énérale?\b|[Dd]éfenseure?\sdes|[Dd]oyen|[Ss]énat(?:eu|ri)|[Dd]éputé|[Mm]anager|[Aa]djoint|[Hh]istorien|[Ss]ociologue|[Mm]agistrat|[Pp]rocureu|[Jj]uge\b
        |[Aa]ssocié|[Cc]onsult|[Ii]ngénieu|[Pp]sych|[Jj]ournalist|[Aa]ut(?:eu|ri)|[Rr]apporteu|[Rr]éférent|[Mm]a[iî]tre\sde|[Gg]arde\sdes|[Cc]hanceli|[Pp]lénipotentiaire|[Rr]oi\b|[Rr]eine\b|[Pp]rince(?:sse)?\b|[ÉéEe]mir\b|[Ss]ultan\b|DGA?\b|P\.?D\.?G\b|CEO\b))
        """;
    private const string Institution = """
        (?:association|amicale|f[ée]d[ée]ration|conf[ée]d[ée]ration|syndicats?|intersyndicale|union|fondation|conseil|comité|commissariat|institut\w*|université|école|agence|(?:haute\ )?autorité|cour|chambre|région|collectivité|ville
        |métropole|communauté|groupe(?:ment)?|société|entreprise|compagnie|caisse|banque|centre|centrale|office|observatoire|collectif|mouvement|mission\ (?:locale|interministérielle)|ministère|ordre|organisation|réseau|académie|rectorat
        |établissement|hôpital|délégation\ (?:générale|interministérielle|aux?)|direction\ (?:générale|centrale|interministérielle|nationale|régionale|départementale)|secrétariat\ général|préfecture|laboratoire|fonds|mutuelle|coopérative|club
        |ligue|barreau|parlement|tribunal|maison|musée|théâtre|port|aéroport|filiale|consortium|cluster|pôle\ de\ compétitivité|alliance|conférence|assemblée|état-major|gendarmerie|police\ nationale)
        """;

    [GeneratedRegex(@"\baudition|\btable[ -]ronde|\bentendre\b|\béchanges?\b[^.;]* avec|\bentretien|\brencontre avec|\ben présence d|\bavec la participation", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Announcing();

    [GeneratedRegex(@"\b(?:examen|désignation|nomination d|nominations|communication d|rapport d|présentation d|discussion|vote|proposition de (?:loi|résolution)|projet de loi|constitution|élection|amendements?|visite|déplacement|participation de|avis|mission flash|conclusions|suite d|lecture)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Work();

    // Une ligne qui commence par une personne, ou par un organisme puis une personne.
    [GeneratedRegex($@"\A(?:[^:]{{2,200}}?(?:\s*:\s*|\s+[–—-]\s+))?[–•\s-]*{Title}\s", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Listed();

    [GeneratedRegex($@"(?<![\w’'])(?:(?<civility>{Title})(?:\s+{Rank})?|(?<=\b(?:du|de|des|et|le|par)\s|[,:]\s|\A){Rank})\s*(?<names>(?!{RoleWord}){FullName}(?:(?:\s*,\s*|\s+et\s+(?:de\s+)?)(?!{RoleWord}|{Title}\s){FullName})*)", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Person();

    [GeneratedRegex($@"(?:\s+et|,)\s+(?!{RoleWord}|{Title}\s)(?<name>{Word}(?:\s+{Particle}?{Word}){{1,3}})\s*,(?=\s*{RoleWord})", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Next();

    [GeneratedRegex(@"\s*,\s*|\s+et\s+(?:de\s+)?", Options)]
    private static partial Regex Between();

    [GeneratedRegex(@"(?:\brapport (?:d['’]information )?(?:présenté )?(?:par|de)|\bloi (?:organique |constitutionnelle )?(?:présentée par|de)|\bprésidée? par|\bremplacement de|\brésolution (?:européenne )?de|\bcommunications? (?:de|par)|\brapporteur\w*(?: de| :)?|\binitiative de|\bauprès de|\b(?:M|Mme))\s+\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Working();

    [GeneratedRegex(@"\b(?:entretien|échanges?|rencontre|réunion)\b(?!.* avec )", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Hosting();

    [GeneratedRegex(@"(?:[,;]\s+(?:puis\s+)?(?:de\s|d['’])|;)\s*\z", Options)]
    private static partial Regex Opening();

    // Un titre qui réunit plusieurs organismes ou un thème n'en désigne aucun.
    [GeneratedRegex(@"\s(?:sur le thème|sur la question)\s|\bPour (?:la|le|les) |\s(?:et|ainsi que) (?:du|de la|des) (?:Barreau|Cour|Tribunal|Conseil|Syndicat|Fédération|Association)\b", Options)]
    private static partial Regex Several();

    [GeneratedRegex(@"\A(?:co-?\s?)?rapporteur", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Rapporteur();

    // Ce qui suit le nom : « , directeur… » ou « (directeur…) ».
    [GeneratedRegex($@"\A\s*(?:\((?<inside>{RoleWord}[^()]*(?:\([^()]*\)[^()]*)*)\)|(?:\([^()]*\))?\s*,\s*|(?=\s{RoleWord}))", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Quality();

    [GeneratedRegex("""
        \s*[;()«•\n]|,?\s+sur\ (?:l[ae]s?|l['’]|son|sa|ses|leur|une?|des|deux)|,?\s+dont\ (?:la|le)\ (?:nomination|reconduction|désignation|candidature|renouvellement)
        |,?\ (?:en\ vue|dans\ l[ae]\ (?:cadre|perspective)|relatif|relative|consacrée?|portant|afin|pour\ (?:avis|l['’]examen|présenter)|proposée?|candidate?|accompagnée?s?|ainsi\ que|puis|sous\ réserve|en\ visio\w*|par\ visio\w*|en\ présence)\b
        |(?<=[^.\s]{4})\.(?:\s|\z)|\s[–—-]+\s|--|(?:,?\s+sur)?\s*:(?:\s|\z)|\s[Àà]\s\d|\s?[ÀàA]\s\d+\s?h|\s\d+\s?h(?:\d|eures)|,?\s+avec\s|,\s+pour\s
        # La suite de l'ordre du jour, ou une autre personne.
        |,\s+(?:et\s+)?(?:discussion|examen|votes?|débat)\b|\s+et\s+(?:discussion\s|examen\s|votes?\s|présentation\sd)
        |(?:,|\s+et|,\s+et)\s+(?:de\s+)?(?=(?:M\.|Mme)\s\p{Lu}|\p{Lu}\p{Ll}+(?:-\p{Lu}\p{Ll}+)?\s\p{Lu}[\p{Lu}-]{2,}\s*,)
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex End();

    [GeneratedRegex(@"(?:[\s,]+(?:et|ou|de|du|des|d['’]|la|le|l['’]|en|à|au|avec|par|puis|sur))+[\s,]*\z", Options)]
    private static partial Regex Dangling();

    [GeneratedRegex(@"(?:\A|[;–—]|\s-\s)\s*-*\s*(?:(?:audition|table[ -]ronde|échanges?|entretien)\b.*?\s(?:de\s|du\s|des\s|d['’]|avec\s))?(?<group>[^;:–—]{2,160}?)\s*(?::|\s[–—-]|,?\sreprésentée?s?\spar)\s*[–-]*\s*\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();

    [GeneratedRegex(@"\A[\s–•-]*(?<group>[^:;]{2,160}?)\s*:\s*\z", Options)]
    private static partial Regex Header();

    // « Audition, ouverte à la presse, de représentants de l'association X : ».
    [GeneratedRegex(@"\b(?:représentante?s|membres|responsables)\s(?=d)(?:de\s|du\s|des\s|d['’])(?<group>[^:;]{2,160}?)\s*(?::[^:]*)?\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Of();

    [GeneratedRegex(@"\A\s*(?:de|du|d['’]|,)\s*(?<group>(?:la |le |l['’])?\p{Lu}[^,;:]{1,150}?)\s*(?:\z|[,;:])", Options)]
    private static partial Regex AfterName();

    [GeneratedRegex(@"\A(?:membres|co-?présidente?s|représentante?s|responsables|délégué\w*s|secrétaires|directeurs|directrices|vice-présidente?s|coprésidente?s|chercheurs|professeurs|fondateurs|fondatrices)\b", Options)]
    private static partial Regex Plural();

    // Une fonction de direction, sans autre précision : « secrétaire générale », « directeur adjoint ».
    [GeneratedRegex(@"\A(?:co-?|vice-)?(?:présidente?|directeur|directrice|secrétaire|délégué\w*|trésori(?:er|ère)|administra(?:teur|trice)|responsable|chargée?|conseill(?:er|ère)|membre|cheffe?|juriste)(?:-directeur|-directrice)?\b[^,]{0,80}\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Bare();

    // Une fonction passée, ou qui ne dit pas un employeur : l'organisme cité n'est pas celui que la personne représente.
    [GeneratedRegex(@"\A(?:ancien|ex-|(?:\w+\s)?(?:adjointe?\s(?:au|à\sla)\s)?maire\b|ministre|premi(?:er|ère)\sministre|secrétaires?\sd['’][ÉEée]tat|garde\sdes|préf|ambassad|avocat|haut[e]?[ -]commissaire|sénat|député|aut(?:eur|rice)|co-?aut|économiste|journalist|adjointe?\sau\smaire)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Elsewhere();

    [GeneratedRegex(@"\A(?:ancien|ex-)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Past();

    [GeneratedRegex($@"(?:,|\set|\smais\saussi)\s+(?={RoleWord}|en\scharge|en\sprésence|dans\s|qui\s)|\s+et\s+(?=à\s)|\s+(?=en\s(?:charge|qualité)\s)|,(?!\s*(?:de|du|des|d['’])\b)\s*", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Another();

    [GeneratedRegex(@"(?<![\w’'])(?:(?:de|à|au sein de|chez|pour|auprès de|près) (?:la |le |l['’])?|du |des |au |aux |d['’])(?=\S)", Options)]
    private static partial Regex Link();

    // Un nom propre, sauf ceux d'un domaine ou d'un territoire, ou un nom d'institution.
    [GeneratedRegex($@"\A[«\s]*(?:(?!(?i:union\seuropéenne))(?i:{Institution})\b|(?!France(?!\s\p{{Lu}})|(?:Universités|[ÉE]tat|Paris|République|Europe|Asie|Nord|Sud|Est|Ouest|Union\seuropéenne|Afrique|Amérique|Affaires|Relations|Ressources|Politiques?|Public|Santé|Recherche|Développement|Communication|Droit|Finances|Projets?|Opérations
        |Stratégi\w*|Patrimoine|Trésor|Numérique|Travail|Agriculture|Environnement|[ÉE]ducation|Culture|Défense|Intérieur|Justice|[ÉE]conomie|Budget|Logement|Territoires?|Services?|Programmes?|Outre-?|[IÎ]le)\b)[\p{{Lu}}\d])", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Body();

    [GeneratedRegex($@"\A{RoleWord}", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Role();

    [GeneratedRegex(@"\A(?:(?:conseil d['’]administration|conseil|comité|bureau|commission|groupe de travail|direction générale|secrétariat général|société civile|police judiciaire|direction)\z|(?-i:\p{Ll}\w*s\s(?:d|qu))|syndicats|organisations|associations|représentant|membres|réunion|\d+\s?h)|\b(?:audition|table ronde)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Vague();

    [GeneratedRegex(@"\A(?:(?:la|le|les)\s|l['’]\s?|(?:conseil d['’]administration|bureau|comité (?:exécutif|directeur|scientifique)|conseil scientifique) (?:de la |de l['’]|du |des |de |d['’]))+", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Articles();

    // « Fédération bancaire française (FBF) ».
    [GeneratedRegex(@"\s*\([^()]*\)?", Options)]
    private static partial Regex Parenthesis();

    // Un organisme écrit sans fonction.
    [GeneratedRegex($@"\A\s*(?:(?i:{Institution}|inspection|direction)\b|\p{{Lu}}{{3,}}\b)", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Service();

    [GeneratedRegex(@"\b(?:victime|mère|père|parente?s?|épou(?:x|se)|veu(?:f|ve)|fils|fille|sœur|frère|témoin|patiente?|malade)\b(?! \p{Lu})", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Private();

    [GeneratedRegex($@"(?<=[\p{{Ll}}\p{{Pe}}\d]|\p{{Lu}}{{2}})(?={Title}\s\p{{Lu}})", Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Glued();

    // Une puce après un point-virgule ou deux points, ou un tiret collé au mot qui précède.
    [GeneratedRegex(@"(?<=[;:])\s*[-–•·]+\s*|(?<=[\p{L}\p{Pe}.,])[-–]\s+(?=\p{Lu})|\s*[•·]\s*|\s*;\s*(?=(?:Examen|Désignation|Nominations?|Votes?|Suite|Échange de vues|Questions diverses|Présentation|Communications?|Création)\b)", Options)]
    private static partial Regex Bullet();

    [GeneratedRegex(@"\b(?:de|avec|réunissant|audition|commune|conjointe|table[ -]ronde)\s*:?\s*\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Unfinished();

    [GeneratedRegex(@"\s+", Options)]
    private static partial Regex Spaces();
}
