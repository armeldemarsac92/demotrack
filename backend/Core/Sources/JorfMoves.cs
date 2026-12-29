using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Llm;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Ce qu'un texte change à un service. Other : le service remplacé, ou celui auquel il est rattaché.
internal sealed record JorfMove(int Line, string Kind, string Body, string? Other, string? Date);

// Les textes d'organisation de l'État : quel service est créé, supprimé, remplacé ou rattaché, et quand.
internal static partial class JorfMoves
{
    // À changer avec la consigne, le format ou le découpage : les articles sont alors relus.
    internal const string Version = "organisation-1";
    internal const string Replacement = "remplacement", Attachment = "rattachement par texte";
    // Written : la date d'effet est écrite dans le texte. Sinon la date du fait est celle de la publication.
    internal const string Written = "effet";
    internal static readonly string[] Kinds = [Claim.Created, Claim.Abolished, Replacement, Attachment];
    private const int MostLines = 60;
    private const int MostCharacters = 8_000;
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private const string Instructions = """
        Tu lis un article du Journal officiel : son titre, puis ses lignes numérotées. Relève ce qu'il change à l'organisation de l'État : les services créés, supprimés, remplacés ou rattachés.
        Un service est une direction, une délégation, un secrétariat général, une inspection, un commissariat, une agence, un établissement public ou un service déconcentré.
        Une ligne de réponse par changement. Recopie les noms mot pour mot, en entier, sans article au début. Une valeur que le texte ne donne pas vaut null.
        - ligne : le numéro de la ligne qui le dit.
        - relation : « créé », « supprimé », « remplace » ou « rattaché ».
        - service : le service créé, supprimé ou rattaché. Pour « remplace », le nouveau service.
        - autre : pour « remplace », l'ancien service. Pour « rattaché », le ministère ou le service dont il dépend. Sinon null.
        - date : la date d'effet, recopiée du texte. La date d'un texte cité n'en est pas une.
        Une fusion donne une ligne « remplace » par ancien service, et une ligne « créé ». « Les mots "direction A" sont remplacés par les mots "direction B" » ou « les références à A sont remplacées par des références à B » donnent « remplace » quand cela vaut pour tous les textes ou pour l'intitulé du service.
        « L'administration centrale du ministère comprend : la direction A » donne « rattaché » pour chaque service de la liste.
        Ne relève pas : les sous-directions, départements internes, bureaux, pôles et sections ; les commissions, comités et conseils ; les emplois et les personnes ; les offices de notaire ; les diplômes ; les fichiers ; les régies de recettes ; les communes ; les textes abrogés ; un service seulement cité ou dont le texte décrit les missions. Un article sans changement donne une liste vide.
        """;

    private static readonly string Schema = JsonSerializer.Serialize(JorfReading.Object(("changements", new
    {
        type = "array",
        items = JorfReading.Object(("ligne", new { type = "integer" }), ("relation", new { type = "string", @enum = new[] { "créé", "supprimé", "remplace", "rattaché" } }), ("service", new { type = "string" }),
            ("autre", new { type = new[] { "string", "null" } }), ("date", new { type = new[] { "string", "null" } }))
    })));

    // Quand tout le texte prend effet : un autre article que celui du changement le dit souvent.
    internal const string Effect = "entrée en vigueur", EffectOf = "texte", Phrase = "phrase";

    internal static bool Concerns(string title, IEnumerable<string> lines) => Organizes(title) && lines.Any(Speaks);

    private static bool Organizes(string title) => Subject().IsMatch(title) && !Unrelated().IsMatch(title);

    // Sans jour écrit (« à la date de nomination du directeur »), la phrase est gardée, sans date.
    internal static Activity? ReadEffect(JorfArticle article)
    {
        if (!Organizes(article.Title))
            return null;
        var found = article.Lines.Select((text, line) => (line, Match: TakesEffect().Match(text))).Where(f => f.Match.Success).ToArray();
        if (found is not [var (at, only)])
            return null;
        var phrase = only.Value.Trim(' ', ',', ';', '.');
        return new($"{article.Id}:vigueur", $"{article.Id}, alinéa {at + 1}", phrase, Effect, article.Title)
        {
            Starts = only.Groups["date"] is { Success: true } date ? JorfRows.Day(date.Value) : null,
            Details = new Dictionary<string, string> { [EffectOf] = article.TextId, [Phrase] = phrase, ["page"] = article.Page }
        };
    }

    private static bool Speaks(string line) => Service().IsMatch(line) && Change().IsMatch(line) || line.EndsWith(':') && Listing().IsMatch(line);

    // Un long article est coupé. Un morceau qui ne parle d'aucun changement n'est pas envoyé.
    internal static IReadOnlyList<Question> Ask(string title, IReadOnlyList<string> lines, int year)
    {
        (title, lines) = JorfReading.WithoutBirth(title, lines, year);
        var questions = new List<Question>();
        string? heading = null;
        for (var start = 0; start < lines.Count;)
        {
            var text = new List<string> { $"Titre : {title}" };
            if (heading is not null)
                text.Add($"Intertitre : {heading}");
            var (end, size, spoken) = (start, 0, heading is not null && Speaks(heading));
            for (; end < lines.Count && end - start < MostLines && (end == start || size + lines[end].Length <= MostCharacters); end++)
            {
                text.Add($"{end + 1}| {lines[end]}");
                size += lines[end].Length;
                spoken |= Speaks(lines[end]);
                if (lines[end].EndsWith(':'))
                    heading = lines[end];
            }
            var input = string.Join('\n', text);
            if (spoken)
                questions.Add(new(Version, Instructions, input, Schema, 1_500 + 2 * input.Length) { Effort = "low" });
            start = end;
        }
        return questions;
    }

    // Les deux noms doivent se lire dans l'article. Un changement sans son service, ou un lien sans son autre service, est écarté.
    internal static IEnumerable<JorfMove> Check(string title, IReadOnlyList<string> lines, int year, JsonElement answer)
    {
        (title, lines) = JorfReading.WithoutBirth(title, lines, year);
        var whole = string.Join(' ', lines.Prepend(title));
        foreach (var item in answer.GetProperty("changements").EnumerateArray())
        {
            var line = item.GetProperty("ligne").GetInt32() - 1;
            var kind = item.GetProperty("relation").GetString() switch { "créé" => Claim.Created, "supprimé" => Claim.Abolished, "remplace" => Replacement, _ => Attachment };
            if (line < 0 || line >= lines.Count || Name("service") is not { } body || !Service().IsMatch(body))
                continue;
            var other = kind is Replacement or Attachment ? Name("autre") : null;
            if (kind is Replacement or Attachment && (other is null || Build.Names.Label(other) == Build.Names.Label(body)))
                continue;
            yield return new(line, kind, body, other, item.GetProperty("date").GetString() is { } date && JorfReading.Holds(JorfReading.Plain(whole), JorfReading.Plain(date)) ? date : null);

            string? Name(string field) => item.GetProperty(field).GetString() is { } raw && Article().Replace(raw.Trim(' ', ',', ';', '.', ':', '«', '»', '"'), "") is { Length: > 5 and < 250 } name
                && JorfReading.Said(name, whole, 1) ? char.ToUpperInvariant(name[0]) + name[1..] : null;
        }
    }

    internal static IEnumerable<Row> Write(JorfArticle article, IEnumerable<JorfMove> moves)
    {
        foreach (var move in moves)
        {
            var key = $"{article.Id}:{Ids.From(move.Kind, Build.Names.Label(move.Body), Build.Names.Label(move.Other ?? "")):N}";
            var (locator, excerpt) = ($"{article.Id}, alinéa {move.Line + 1}", JorfPowers.Cut(article.Lines[move.Line], move.Body));
            var ministry = move.Other is { } above && above.StartsWith("minist", StringComparison.OrdinalIgnoreCase) ? above : null;
            var other = move.Other is null ? null : Mention("autre", move.Other, null);
            var body = Mention("service", move.Body, ministry);
            yield return body;
            if (other is not null)
                yield return other;
            var effect = JorfRows.Day(move.Date);
            yield return new Claim(key, locator, excerpt, move.Kind)
            {
                Org = body, OtherOrg = other, Title = move.Body, Starts = effect ?? SourceDate.Parse(article.Published),
                Attributes = new Dictionary<string, string>
                {
                    ["acte"] = article.Title, ["texte"] = article.TextId, ["publié_le"] = article.Published, ["page"] = article.Page, [Written] = effect is null ? "non" : "oui"
                }
            };

            // « Secrétariat général » ne désigne rien sans son ministère.
            OrgMention Mention(string side, string name, string? within) => new($"{key}:{side}", locator, excerpt, name)
            {
                Attributes = within is not null && name.Count(c => c == ' ') < 2 ? new Dictionary<string, string> { ["ministère"] = within } : new()
            };
        }
    }

    private const string Bodies = @"\b(?:directions?|délégations?|secrétariats?|inspections?|services?|commissariats?|missions?|agences?|offices?|instituts?|centres?|autorités?|établissements?|préfectures?|trésoreries?|administrations?)\b";

    [GeneratedRegex(Bodies + @"|\borganis(?:ation|ant)\b|\bréorganisation\b|\bministères?\b", Options)]
    private static partial Regex Subject();

    // Des créations qui ne sont pas celles d'un service de l'État.
    [GeneratedRegex(@"\b(?:notaires?|huissiers?|commissaires? de justice|commissaires?-priseurs?|sociétés? civiles? professionnelles?|suppression d['’]un office|régies? (?:de|d['’])|traitements? (?:automatisé|de données|d['’]informations)|diplômes?|certificats?|baccalauréat|concours|examens?|délégation de signature|commissions? administratives?|comités? techniques?|temps de travail|titre professionnel|taxe)\b", Options)]
    private static partial Regex Unrelated();

    [GeneratedRegex(Bodies, Options)]
    private static partial Regex Service();

    [GeneratedRegex(@"\b(?:créée?s?|institué\w*|supprimé\w*|rattaché\w*|remplacé\w*|remplacent|devien\w+|prend le nom|dénommée?s?|dissoute?s?|dissous|fusion\w*|substitu\w+|succède\w*|regroup\w+|placée?s? (?:sous|auprès)|transformé\w*|transformation)\b", Options)]
    private static partial Regex Change();

    [GeneratedRegex(@"\b(?:comprend|comprennent|composée?s? (?:de|des|d['’])|constituée?s? (?:de|des|d['’]))\b", Options)]
    private static partial Regex Listing();

    // Tout le texte, à une seule date : ni « l'article 2 du présent décret », ni « à l'exception de l'article 18 ».
    [GeneratedRegex(@"(?<!\barticles?\b[^.;]{0,80})(?:\b(?:L['’]ensemble des dispositions|Les dispositions|Les mesures) du présent (?:décret|arrêté)|\b[Ll]e présent (?:décret|arrêté)|\bprésent (?:décret|arrêté), qui(?: sera publié au Journal officiel de la République française et)?) (?:entre(?:nt|ra|ront)?|prend(?:ra|ront)?|prennent) (?:en vigueur|effet),? (?:(?:le|au|à compter du) (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})(?=\s*(?:[.;]|\z|et sera publié))|(?!(?:le|au|à compter du) [0-9])(?:[^.;]|\.(?!\s|\z)){5,300}(?=[.;]|\z))(?![^.]*\b(?:exception|sauf)\b)", Options)]
    private static partial Regex TakesEffect();

    [GeneratedRegex(@"\A(?:l[ae]s? |l['’]|une? |des )", Options)]
    private static partial Regex Article();
}
