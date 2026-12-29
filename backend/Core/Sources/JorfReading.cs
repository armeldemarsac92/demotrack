using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Llm;

namespace Demotrack.Core.Sources;

// Une mesure lue dans un article : qui, quelle fonction, où, et quand. Une valeur absente du texte est vide.
internal sealed record JorfMeasure(int Line, bool End, string? Civility, string? Given, string? Family, string? Quality, string? Title,
    string? Organization, bool Deduced, string? Place, string? Date, string? Previous)
{
    internal bool Complete => Family is not null && Title is not null;
}

// Le seul point d'entrée vers le LLM pour le Journal officiel : un article entre, des mesures contrôlées sortent.
internal static partial class JorfReading
{
    // À changer avec la consigne, le format ou le découpage : les articles sont alors relus.
    internal const string Version = "jorf-1";
    private const int MostLines = 40;
    private const int MostCharacters = 6_000;

    private const string Instructions = """
        Tu lis un article du Journal officiel : son titre, puis ses lignes numérotées. Relève chaque mesure qui nomme une personne à une fonction ou qui met fin à sa fonction.
        Une ligne de réponse par personne et par fonction. Recopie les valeurs mot pour mot, sans corriger ni compléter. Une valeur que le texte ne donne pas vaut null.
        - ligne : le numéro de la ligne qui nomme la personne.
        - mesure : « nomination » pour une nomination, une affectation, un détachement, un renouvellement, un maintien, une promotion, une désignation ou une élection. « fin » pour une cessation, une démission, une radiation, une retraite ou une décharge de fonctions.
        - civilite : M. ou Mme. prenoms et nom : ceux de la personne, sans titre ni grade. « M. Giraud (Pierre, Laurent) » a pour prénoms « Pierre, Laurent » et pour nom « Giraud ».
        - qualite : ce que la personne est au moment de l'acte, écrit après son nom : corps, grade ou fonction actuelle.
        - fonction : la fonction que la mesure donne ou retire, avec tout son intitulé. Elle peut être écrite dans un titre de liste ou dans le titre de l'acte. Pour une promotion, c'est le grade obtenu.
        - organisme : le service, l'établissement, la juridiction ou le cabinet où la fonction s'exerce, recopié du texte.
        - organisme_deduit : seulement si organisme vaut null et que la fonction désigne sans doute possible un organisme. « Préfet du Lot » : « Préfecture du Lot ». Sinon null.
        - lieu : la commune, le département ou la région de la fonction.
        - date : la date d'effet de cette mesure, recopiée du texte. La date de signature de l'acte n'en est pas une.
        - fonction_precedente : la fonction que le texte dit quittée ou exercée juste avant.
        Ne relève pas : la personne remplacée, sauf si le texte met fin à ses fonctions ; les signataires ; les délégations de signature ; les décorations. Un article sans mesure donne une liste vide.
        """;

    private static readonly string[] Texts = ["civilite", "prenoms", "nom", "qualite", "fonction", "organisme", "organisme_deduit", "lieu", "date", "fonction_precedente"];

    private static readonly string Schema = JsonSerializer.Serialize(Object(("mesures", new
    {
        type = "array",
        items = Object([("ligne", new { type = "integer" }), ("mesure", new { type = "string", @enum = new[] { "nomination", "fin" } }), .. Texts.Select(t => (t, (object)new { type = new[] { "string", "null" } }))])
    })));

    internal static object Object(params (string Name, object Value)[] fields) =>
        new { type = "object", properties = fields.ToDictionary(f => f.Name, f => f.Value), required = fields.Select(f => f.Name), additionalProperties = false };

    // Une longue liste est coupée en plusieurs questions. Chacune rappelle le titre et le dernier intertitre. Un morceau qui ne nomme personne n'est pas envoyé.
    internal static IReadOnlyList<Question> Ask(string title, IReadOnlyList<string> lines, int year)
    {
        (title, lines) = WithoutBirth(title, lines, year);
        var questions = new List<Question>();
        string? heading = null;
        for (var start = 0; start < lines.Count;)
        {
            var text = new List<string> { $"Titre : {title}" };
            if (heading is not null)
                text.Add($"Intertitre : {heading}");
            var size = 0;
            var end = start;
            while (end < lines.Count && end - start < MostLines && (end == start || size + lines[end].Length <= MostCharacters))
                size += lines[end++].Length;
            end = BeforeACutRow(lines, start, end);
            foreach (var at in Enumerable.Range(start, end - start))
            {
                text.Add($"{at + 1}| {lines[at]}");
                if (lines[at].EndsWith(':'))
                    heading = lines[at];
            }
            var input = string.Join('\n', text);
            if (JorfActs.CitesSomeone(title, lines.Skip(start).Take(end - start)))
                questions.Add(new(Version, Instructions, input, Schema, 1_500 + 2 * input.Length) { Effort = "low" });
            start = end;
        }
        return questions;
    }

    // Un tableau tient chaque personne sur plusieurs lignes : son nom, puis son administration et sa ville. Coupée au milieu, la suivante prendrait les siennes.
    private static int BeforeACutRow(IReadOnlyList<string> lines, int start, int end)
    {
        if (end == lines.Count || Enumerable.Range(start, end - start).Where(i => JorfActs.IsOnlyAName(lines[i])).TakeLast(3).ToArray() is not [var first, var second, var last])
            return end;
        var row = last - second;
        return second - first == row && last + row > end && last > start ? last : end;
    }

    // Chaque valeur doit figurer dans le texte envoyé. Sinon elle est effacée, et le reste de la ligne demeure.
    internal static IEnumerable<JorfMeasure> Check(string title, IReadOnlyList<string> lines, int year, JsonElement answer)
    {
        (title, lines) = WithoutBirth(title, lines, year);
        var whole = Plain(string.Join(' ', lines.Prepend(title)));
        var agreed = $" {Agreed(string.Join(' ', lines.Prepend(title)))} ";
        foreach (var item in answer.GetProperty("mesures").EnumerateArray())
        {
            var line = item.GetProperty("ligne").GetInt32() - 1;
            if (line < 0 || line >= lines.Count)
                continue;
            // Le nom se trouve sur la ligne citée. Quand elle n'est que l'intertitre, une seule autre ligne doit porter ce nom et ces prénoms.
            if (!Names(line) && Enumerable.Range(0, lines.Count).Where(Names).Take(2).ToArray() is [var only])
                line = only;
            var here = Plain(lines[line]);
            var organization = Said("organisme", 1);
            var deduced = organization is null ? Value("organisme_deduit") : null;
            if (deduced is not null && !Proven(deduced, whole))
                deduced = null;
            yield return new(line, item.GetProperty("mesure").GetString() == "fin", Civility(), Text("prenoms", here), Text("nom", here), Said("qualite", 1),
                Said("fonction", MostPassages), organization ?? deduced, deduced is not null, Text("lieu", whole), Text("date", whole), Said("fonction_precedente", 1));

            bool Names(int at) => Value("nom") is { } name && Plain(lines[at]) is var text && Holds(text, Plain(name)) && (Value("prenoms") is not { } given || Holds(text, Plain(given)));
            // « MM. » donne « M. » pour chacun.
            string? Civility() => Value("civilite") is { } value && whole.Contains(Plain(value), StringComparison.Ordinal) ? item.GetProperty("civilite").GetString()!.Trim(' ', ',', ';') : null;
            string? Raw(string name) => item.GetProperty(name).GetString() is { } value ? AsWritten(value, lines) : null;
            string? Value(string name) => Raw(name)?.Trim(' ', ',', ';', '.') is { Length: > 0 } value ? value : null;
            string? Text(string name, string within) => Value(name) is { } value && Holds(within, Plain(value)) ? Raw(name)!.Trim(' ', ',', ';') : null;
            string? Said(string name, int passages) => Value(name) is { } value && Passages(Agreed(value).Split(' '), agreed) <= passages ? Raw(name)!.Trim(' ', ',', ';') : null;
        }
    }

    // Un organisme déduit d'une fonction n'a pas de nom propre que le texte ignore.
    internal static bool Proven(string deduced, string whole) => Proper().Matches(deduced).All(m => whole.Contains(Plain(m.Value), StringComparison.Ordinal));

    // Le modèle prend parfois une lettre à un autre alphabet : « FRANҪOIS » avec un Ç cyrillique. Le texte dit laquelle c'est.
    private static string AsWritten(string value, IReadOnlyList<string> lines) => !Foreign().IsMatch(value) ? value
        : lines.Select(line => Regex.Match(line, Foreign().Replace(Regex.Escape(value), @"\p{L}"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).FirstOrDefault(m => m.Success)?.Value ?? value;

    [GeneratedRegex(@"[\p{IsGreek}\p{IsCyrillic}]")]
    private static partial Regex Foreign();

    // Des mots entiers : « Amour » ne se lit pas dans « Amoura », ni « 1 mai » dans « 11 mai ».
    internal static bool Holds(string text, string value)
    {
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (at + value.Length == text.Length || !char.IsLetterOrDigit(text[at + value.Length])))
                return true;
        return false;
    }

    // « Sont nommés membres titulaires : » devient « membre titulaire ». Une fonction se lit souvent en plusieurs endroits : le titre, l'intertitre et la ligne.
    private const int MostPassages = 3;

    internal static bool Said(string value, string text, int passages) => Passages(Agreed(value).Split(' '), $" {Agreed(text)} ") <= passages;

    // En combien de passages du texte se lit cette valeur, aux accords près. Un seul mot absent suffit à l'écarter.
    internal static int Passages(string[] words, string text)
    {
        var count = 0;
        for (var start = 0; start < words.Length; count++)
        {
            var end = words.Length;
            while (end > start && !text.Contains($" {string.Join(' ', words[start..end])} ", StringComparison.Ordinal))
                end--;
            if (end == start)
                return int.MaxValue;
            start = end;
        }
        return count;
    }

    // Les mots sans leur accord en genre et en nombre : « directrices générales » et « directeur général » se valent.
    internal static string Agreed(string text) => string.Join(' ', Names.Label(text).Split(' ').Select(word => word.Length < 4 ? word : Endings().Replace(word, m =>
        m.Groups["eur"].Success ? "eur" : m.Groups["al"].Success ? "al" : m.Groups["er"].Success ? "er" : m.Groups["if"].Success ? "if" : m.Groups["n"].Success ? "n" : "")));

    [GeneratedRegex("(?:(?<eur>rice|eur|euse)s?|(?<al>aux|ales?|als?)|(?<er>eres?|ers?)|(?<if>ives?|ifs?)|(?<n>nnes?)|[esx]+)$")]
    private static partial Regex Endings();

    // Une date de naissance n'est jamais envoyée. Le texte ne la signale pas toujours : « Fictif (Alix), 12 mars 1960, capitaine ».
    // Toute date trop ancienne pour être celle d'une mesure est donc retirée, même celle d'une loi.
    private const int YoungestAge = 15;

    internal static (string Title, IReadOnlyList<string> Lines) WithoutBirth(string title, IReadOnlyList<string> lines, int year)
    {
        // Un tableau avec une colonne « Date de naissance » : chaque case est une ligne, et les dates y sont seules.
        var column = lines.Any(l => l.Length < 60 && l.Contains("naissance", StringComparison.OrdinalIgnoreCase));
        return (Clean(title), [.. lines.Select(l => column && OnlyDate().IsMatch(l) ? "" : Clean(l))]);

        string Clean(string line)
        {
            var kept = AnyDate().Replace(Birth().Replace(line, ""), m => Old(m.Groups["year"].Value) ? "" : m.Value);
            // Dans le doute, la ligne entière reste ici.
            return BornOn().IsMatch(kept) || BornNear().Matches(kept).Any(m => Old(m.Groups["year"].Value)) ? "" : kept;
        }

        // « 12/03/60 » : deux chiffres désignent une année du XXe siècle.
        bool Old(string written) => int.Parse(written, CultureInfo.InvariantCulture) is var y && (y < 100 ? y + 1900 : y) <= year - YoungestAge;
    }

    private const string Day = @"\d{1,2}\s*(?:er)?\s+\p{L}{3,9}\.?\s+(?:\d{4}|\d{2}\b)|\d{1,2}\s*[./-]\s*\d{1,2}\s*[./-]\s*(?:\d{4}|\d{2})";
    private const string Born = @"(?i:\bnée?s?(?:\(e\))?(?:\(?s\)?)?(?!\w)|\bnaissance\b)";
    private const string Town = @"(?:\s*,?\s*à\s+(?:(?:l['’]|[Ll]e |[Ll]a |[Ll]es )?\p{Lu}[\p{L}'’\-]*(?:\s+(?:de |du |d['’]|la |le |les |sur |en )*\p{Lu}[\p{L}'’\-]*)*)(?:\s*\([^)]*\))?)?";

    [GeneratedRegex(@"^\W*(?:" + Day + @"|\d{4})\W*$")]
    private static partial Regex OnlyDate();

    // Un jour, un mois ou une année entre parenthèses.
    [GeneratedRegex(@"(?<!\d)(?:(?:\d{1,2}\s*(?:er)?\s+)?\b(?i:janvier|f[ée]vrier|mars|avril|mai|juin|juillet|ao[ûu]t|septembre|octobre|novembre|d[ée]cembre)\s+(?<year>\d{4}|\d{2}(?!\s*(?:h\b|heures|%)))|\d{1,2}\s*[./-]\s*\d{1,2}\s*[./-]\s*(?<year>\d{4}|\d{2})|(?<=\()\s*(?<year>\d{4})\s*(?=\)))(?!\d)")]
    private static partial Regex AnyDate();

    [GeneratedRegex(Born + @"\s*:?\s*(?:(?:le|les|en)\s+)?\d")]
    private static partial Regex BornOn();

    [GeneratedRegex(Born + @"[^;]{0,80}?\b(?<year>\d{4})\b")]
    private static partial Regex BornNear();

    // La casse, les espaces et les variantes d'apostrophe ou de tiret ne font pas une valeur inventée.
    internal static string Plain(string text) => Spaces().Replace(text.ToLowerInvariant().Replace('’', '\'').Replace('‑', '-').Replace('–', '-'), " ").Trim(' ', ',', ';', '.');

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Les mots propres au nom déduit : « Lot » dans « Préfecture du Lot ».
    [GeneratedRegex(@"(?<!^)\b\p{Lu}[\p{L}\-]+")]
    private static partial Regex Proper();

    [GeneratedRegex(@"\s*[,(]?\s*(?i:\bdate de )?" + Born + @"\s*:?\s*(?:le\s+)?(?:" + Day + @"|en\s+(?:\p{L}+\s+)?\d{4})" + Town + @"\)?")]
    private static partial Regex Birth();
}
