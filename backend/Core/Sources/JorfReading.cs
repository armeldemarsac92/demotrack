using System.Text.Json;
using System.Text.RegularExpressions;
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

    private static object Object(params (string Name, object Value)[] fields) =>
        new { type = "object", properties = fields.ToDictionary(f => f.Name, f => f.Value), required = fields.Select(f => f.Name), additionalProperties = false };

    // Une longue liste est coupée en plusieurs questions. Chacune rappelle le titre et le dernier intertitre.
    internal static IReadOnlyList<Question> Ask(string title, IReadOnlyList<string> lines)
    {
        // Un tableau avec une colonne « Date de naissance » : chaque case est une ligne, et les dates y sont seules.
        if (lines.Any(l => l.Length < 60 && l.Contains("naissance", StringComparison.OrdinalIgnoreCase)))
            lines = [.. lines.Select(l => OnlyDate().IsMatch(l) ? "" : l)];
        var questions = new List<Question>();
        string? heading = null;
        for (var start = 0; start < lines.Count;)
        {
            var text = new List<string> { $"Titre : {WithoutBirth(title)}" };
            if (heading is not null)
                text.Add($"Intertitre : {WithoutBirth(heading)}");
            var size = 0;
            var end = start;
            for (; end < lines.Count && end - start < MostLines && (end == start || size + lines[end].Length <= MostCharacters); end++)
            {
                text.Add($"{end + 1}| {WithoutBirth(lines[end])}");
                size += lines[end].Length;
                if (lines[end].EndsWith(':'))
                    heading = lines[end];
            }
            var input = string.Join('\n', text);
            questions.Add(new(Version, Instructions, input, Schema, 1_500 + 2 * input.Length) { Effort = "low" });
            start = end;
        }
        return questions;
    }

    // Chaque valeur doit figurer dans l'article. Sinon elle est effacée, et le reste de la ligne demeure.
    internal static IEnumerable<JorfMeasure> Check(string title, IReadOnlyList<string> lines, JsonElement answer)
    {
        var whole = Plain(string.Join(' ', lines.Prepend(title)));
        foreach (var item in answer.GetProperty("mesures").EnumerateArray())
        {
            var line = item.GetProperty("ligne").GetInt32() - 1;
            if (line < 0 || line >= lines.Count)
                continue;
            // Le nom se trouve sur la ligne citée, pas ailleurs dans l'article.
            var here = Plain(lines[line]);
            var organization = Text("organisme", whole);
            var deduced = organization is null ? Value("organisme_deduit") : null;
            if (deduced is not null && !Proper().Matches(deduced).Select(m => Plain(m.Value)).ToArray().All(w => whole.Contains(w, StringComparison.Ordinal)))
                deduced = null;
            yield return new(line, item.GetProperty("mesure").GetString() == "fin", Text("civilite", whole), Text("prenoms", here), Text("nom", here), Text("qualite", whole),
                Text("fonction", whole), organization ?? deduced, deduced is not null, Text("lieu", whole), Text("date", whole), Text("fonction_precedente", whole));

            string? Value(string name) => item.GetProperty(name).GetString()?.Trim(' ', ',', ';', '.') is { Length: > 0 } value ? value : null;
            string? Text(string name, string within) => Value(name) is { } value && within.Contains(Plain(value), StringComparison.Ordinal) ? item.GetProperty(name).GetString()!.Trim(' ', ',', ';') : null;
        }
    }

    // Une date de naissance n'est jamais envoyée, ni la ville qui la suit.
    internal static string WithoutBirth(string line) => Birth().Replace(line, "");

    [GeneratedRegex(@"^\W*(?:\d{1,2}(?:er)?\s+\p{L}+\s+\d{4}|\d{1,2}[./-]\d{1,2}[./-]\d{2,4}|\d{4})\W*$")]
    private static partial Regex OnlyDate();

    // La casse, les espaces et les variantes d'apostrophe ou de tiret ne font pas une valeur inventée.
    private static string Plain(string text) => Spaces().Replace(text.ToLowerInvariant().Replace('’', '\'').Replace('‑', '-').Replace('–', '-'), " ").Trim(' ', ',', ';', '.');

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Les mots propres au nom déduit : « Lot » dans « Préfecture du Lot ».
    [GeneratedRegex(@"(?<!^)\b\p{Lu}[\p{L}\-]+")]
    private static partial Regex Proper();

    [GeneratedRegex(@"\s*[,(]?\s*\b(?i:née?s?|date de naissance|naissance)\b\s*:?\s*(?:le\s+)?(?:\d{1,2}(?:er)?\s+\p{L}+\s+\d{4}|\d{1,2}[./-]\d{1,2}[./-]\d{2,4}|en\s+(?:\p{L}+\s+)?\d{4})(?:\s*,?\s*à\s+(?:(?:l['’]|[Ll]e |[Ll]a |[Ll]es )?\p{Lu}[\p{L}'’\-]*(?:\s+(?:de |du |d['’]|la |le |les |sur |en )*\p{Lu}[\p{L}'’\-]*)*)(?:\s*\([^)]*\))?)?\)?", RegexOptions.CultureInvariant)]
    private static partial Regex Birth();
}
