using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les opérateurs de l'État, d'après les annexes des projets de loi de finances.
// La liste donne le programme budgétaire de chaque opérateur. Les fichiers de l'année suivante disent quel ministère porte ce programme.
internal sealed partial class Operateurs : Source
{
    private const string Budget = "https://data.economie.gouv.fr/api/explore/v2.1/catalog/datasets/";

    internal override string Name => "operateurs";
    internal override string License => "Licence ouverte 2.0 · Direction du budget";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>(
    [
        new("liste-2026", "https://static.data.gouv.fr/resources/projet-de-loi-de-finances-pour-2026-plf-2026-jaune-operateurs-de-letat-liste-des-operateurs-et-categories/20260113-145343/plf2026-jauneoperateurs.csv", new(2026, 1, 13), Archived: true),
        new("budgets-2027", Budget + "plf-2027-operateurs-budgets-initiaux-destination/exports/json", new(2026, 11, 24), Archived: true),
        new("subventions-2027", Budget + "plf-2027-pap-operateurs-subventions-lfi-n-1-et-plf-n/exports/json", new(2026, 11, 9), Archived: true)
    ]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition) =>
        edition.ExternalId.StartsWith("liste", StringComparison.Ordinal) ? ReadList(content) : ReadBudget(content, edition.ExternalId.StartsWith("budgets", StringComparison.Ordinal));

    private static IEnumerable<Row> ReadList(Stream content)
    {
        using var reader = new StreamReader(content, CodePagesEncodingProvider.Instance.GetEncoding(1252)!);
        var number = 0;
        var lines = Cells(reader.ReadToEnd()).Skip(1).ToArray();
        var groups = lines.Where(l => l.Length > 1 && l[1].Length > 0).Select(l => l[0]).ToHashSet(StringComparer.Ordinal);
        // « INSTITUT REGIONAL D'ADMINISTRATION - BASTIA » et « … - LILLE » : un même nom à plusieurs endroits, comme dans SIRENE.
        var spread = lines.Where(l => l.Length > 1).Select(l => Located().Match(l[1])).Where(m => m.Success).GroupBy(m => m.Groups["name"].Value).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var cells in lines)
        {
            var locator = $"opérateur {++number}";
            if (cells is not [var group, var member, var status, var programme, ..] || Programme().Match(programme) is not { Success: true } match)
            {
                yield return new Rejection(locator, locator, "ligne sans programme budgétaire");
                continue;
            }
            // La ligne d'une catégorie, sans opérateur, ne désigne personne.
            var name = member.Length > 0 ? member : group;
            if (member.Length == 0 && groups.Contains(group))
            {
                yield return new Rejection(locator, locator, "catégorie sans opérateur");
                continue;
            }
            var budget = Budgeted(match.Groups["number"].Value, match.Groups["name"].Value, locator, programme.ReplaceLineEndings(" · "));
            var title = Located().Match(name) is { Success: true } local && spread.Contains(local.Groups["name"].Value)
                ? $"{local.Groups["name"].Value} ({CultureInfo.GetCultureInfo("fr-FR").TextInfo.ToTitleCase(local.Groups["place"].Value.ToLowerInvariant())})" : Trial().Replace(name, "");
            var operatorOf = Named(name, locator, $"{name}, {status}, {programme.ReplaceLineEndings(" · ")}", null, title) with
            {
                Attributes = Attributes(("statut", status), ("categorie", member.Length > 0 ? group : null))
            };
            yield return budget;
            yield return operatorOf;
            yield return new Claim($"{name}:{budget.Key}", locator, operatorOf.Excerpt, "rattachement") { Org = operatorOf, OtherOrg = budget };
            if (member.Length == 0)
                continue;
            var category = Named(group, locator, operatorOf.Excerpt, Category);
            yield return category;
            yield return new Claim($"{name}:{group}", locator, $"{group} : {operatorOf.Excerpt}", "rattachement") { Org = operatorOf, OtherOrg = category };
        }
    }

    private static IEnumerable<Row> ReadBudget(Stream content, bool leading)
    {
        using var json = JsonDocument.Parse(content);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (line, i) in json.RootElement.EnumerateArray().Select((line, i) => (line, i)))
        {
            var (number, label, ministry) = leading
                ? (Text(line, "programme_chef_de_file_en_nomenclature_2027"), Text(line, "programme_chef_de_file_en_nomenclature_20270"), Text(line, "ministere_du_programme_chef_de_file_en_nomenclature_2027"))
                : (Text(line, "programme"), Text(line, "libelle_programme"), Text(line, "ministere"));
            if (number is null || label is null || ministry is null)
            {
                yield return new Rejection($"/{i}", $"/{i}", "ligne sans programme ou sans ministère");
                continue;
            }
            var budget = Budgeted(number, label, $"/{i}", $"Programme {number} · {label} · {ministry}");
            var above = Named(ministry == "Services du Premier ministre" ? "Premier ministre" : $"Ministère {ministry}", $"/{i}", $"Ministère du programme budgétaire : {ministry}", "ministère");
            yield return above;
            if (seen.Add(number))
            {
                yield return budget;
                yield return new Claim($"{budget.Key}:{above.Key}", $"/{i}", budget.Excerpt, "rattachement") { Org = budget, OtherOrg = above };
            }
            if (!leading || Text(line, "operateur_ou_categorie_d_operateurs_en_nomenclature_2027") is not { } name || !seen.Add(name))
                continue;
            // Un programme supprimé en 2027 ne dit plus rien : la catégorie donne alors le ministère.
            var siren = Text(line, "siren_si_un_seul_operateur");
            var subject = Named(name, $"/{i}", $"{name}, {(siren is null ? "" : $"SIREN {siren}, ")}ministère du programme budgétaire : {ministry}", siren is null ? Category : null) with { Identifiers = siren is null ? [] : [new("siren", siren)] };
            yield return subject;
            yield return new Claim($"{name}:{above.Key}", $"/{i}", subject.Excerpt, "rattachement") { Org = subject, OtherOrg = above };
        }
    }

    private static OrgMention Budgeted(string number, string label, string locator, string excerpt) =>
        new($"programme:{number}", locator, excerpt, $"Programme {number} – {label.Trim()}") { Kind = Kind, Identifiers = [new("budget:programme", number)] };

    // Des regroupements, pas des tutelles.
    internal const string Kind = "programme budgétaire";
    internal const string Category = "catégorie d'opérateurs";

    // « ADEME - Agence de la transition écologique » : le sigle passe entre parenthèses, comme partout ailleurs.
    private static OrgMention Named(string name, string locator, string excerpt, string? kind, string? title = null) =>
        new(name, locator, excerpt, Acronym().Replace(string.Join(' ', (title ?? name).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), m => $"{m.Groups[2]} ({m.Groups[1].Value.ToUpperInvariant()})")) { Kind = kind };

    // Un champ entre guillemets peut contenir un retour à la ligne.
    private static IEnumerable<string[]> Cells(string text)
    {
        var (row, cell, quoted) = (new List<string>(), new StringBuilder(), false);
        foreach (var c in text.ReplaceLineEndings("\n"))
            if (c == '"')
                quoted = !quoted;
            else if (quoted || c is not (';' or '\n'))
                cell.Append(c);
            else
            {
                row.Add(cell.ToString().Trim());
                cell.Clear();
                if (c != '\n')
                    continue;
                yield return [.. row];
                row.Clear();
            }
    }

    [GeneratedRegex(@"\n(?<number>\d+) [–-] (?<name>.+)$")]
    private static partial Regex Programme();

    [GeneratedRegex(@"^(?<name>(?:(?! - ).){12,}) - (?<place>[\p{Lu}][\p{Lu}' -]+)$")]
    private static partial Regex Located();

    // Un statut provisoire, que le nom officiel ne porte pas. La faute est dans la liste.
    [GeneratedRegex(@"\s+-\s+établissement(?: public)? ex(?:pér|épr)imental$", RegexOptions.IgnoreCase)]
    private static partial Regex Trial();

    [GeneratedRegex(@"^(?=\S*\p{Lu}\S*\p{Lu})(\S{2,12}) [–-] (.{8,})$")]
    private static partial Regex Acronym();
}
