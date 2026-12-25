using System.Globalization;
using System.Text;
using System.Text.Json;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les conseillers régionaux en exercice : le Répertoire national des élus, et la liste plus détaillée que publie la région Île-de-France.
internal sealed class ConseillersRegionaux : Source
{
    private const string Mandate = "Conseiller régional";
    private const string Executive = "fonction exécutive";
    private const string Register = "rne";
    private const string Region = "https://data.iledefrance.fr/api/explore/v2.1/catalog/datasets/liste-des-conseillers-regionaux";

    internal override string Name => "conseillers-regionaux";
    internal override string License => "Licence ouverte 2.0 · Ministère de l'Intérieur et région Île-de-France";
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var register = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/repertoire-national-des-elus-1/", token));
        var file = Items(register.RootElement, "resources").Select(r => r.Item).First(r => Text(r, "title")?.StartsWith("elus-conseillers-regionaux", StringComparison.Ordinal) == true);
        using var list = JsonDocument.Parse(await client.GetStringAsync(Region + "/", token));
        return
        [
            new(Register, Text(file, "url")!, Day(Text(file, "last_modified"))),
            new("ile-de-france", $"{Region}/exports/json?select=id,mandature,prenom,nom,date_debut_mandat,fonction_executif&order_by=id", Day(Text(list.RootElement.GetProperty("metas").GetProperty("default"), "modified")))
        ];

        static DateOnly? Day(string? date) => SourceDate.Parse(date)?.Value;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition) => edition.ExternalId == Register ? ReadRegister(content) : ReadRegion(content);

    private static IEnumerable<Row> ReadRegister(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.UTF8);
        var header = (reader.ReadLine() ?? "").Split(';');
        int Column(string name) => Array.IndexOf(header, name) is >= 0 and var found ? found : throw new InvalidDataException($"La colonne « {name} » a disparu.");
        var (code, region, family, given, sex, birth) = (Column("Code de la région"), Column("Libellé de la région"), Column("Nom de l'élu"), Column("Prénom de l'élu"), Column("Code sexe"), Column("Date de naissance"));
        var (starts, title, since) = (Column("Date de début du mandat"), Column("Libellé de la fonction"), Column("Date de début de la fonction"));
        var councils = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var number = 2; reader.ReadLine() is { } line; number++)
        {
            var place = $"ligne {number}";
            var c = line.Split(';').Select(cell => cell.Trim()).ToArray();
            if (c.Length != header.Length || new[] { code, region, family, given }.Any(i => c[i] == ""))
            {
                yield return new Rejection(place, place, "élu sans nom ou sans région");
                continue;
            }
            if (!councils.TryGetValue(c[code], out var council))
                yield return councils[c[code]] = council = Council(c[code], c[region], place);
            // Le fichier ne numérote pas les élus. Deux homonymes de la même région sont deux personnes.
            var key = $"{Register}:{c[code]}:{Names.Label($"{c[family]} {c[given]}")}:{c[starts]}";
            seen[key] = seen.GetValueOrDefault(key) + 1;
            if (seen[key] > 1)
                key += $":{seen[key]}";
            var person = new PersonMention(key, place, $"{c[given]} {c[family]}, {c[region]}", $"{c[given]} {c[family]}", c[given], c[family])
            {
                Civility = c[sex] == "F" ? "Mme" : c[sex] == "M" ? "M." : null, Birth = c[birth]
            };
            foreach (var row in Office(person, council, c[starts], c[title], c[since]))
                yield return row;
        }
    }

    private static IEnumerable<Row> ReadRegion(Stream content)
    {
        using var json = JsonDocument.Parse(content);
        var council = Council("11", "Île-de-France", "$");
        yield return council;
        foreach (var (row, i) in json.RootElement.EnumerateArray().Select((r, i) => (r, i)))
        {
            var place = $"$[{i}]";
            if (Text(row, "id") is not { } id || Text(row, "mandature") is not { } term || Text(row, "prenom") is not { } given || Text(row, "nom") is not { } family)
            {
                yield return new Rejection(place, place, "élu sans nom ou sans numéro");
                continue;
            }
            // Le numéro ne vaut que pour une mandature.
            var person = new PersonMention($"idf:{term}:{id}", place, $"{given} {family}, mandature {term}", $"{given} {family}", given, family) { Identifiers = [new($"idf:{term}", id)] };
            foreach (var fact in Office(person, council, Text(row, "date_debut_mandat"), Text(row, "fonction_executif"), null))
                yield return fact;
        }
    }

    private static OrgMention Council(string code, string region, string place)
    {
        // « Pays De La Loire » : le répertoire met une majuscule à chaque mot.
        var words = region.Replace("-De-", "-de-").Replace(" De La ", " de la ").Replace(" D'", " d'").Replace("-La-", "-la-");
        return new($"region:{code}", place, $"Conseil régional, {region}, région {code}", $"Conseil régional {words}") { Kind = "conseil régional", Identifiers = [new("insee:REG", code)] };
    }

    private static IEnumerable<Row> Office(PersonMention person, OrgMention council, string? starts, string? title, string? since)
    {
        yield return person;
        yield return new Claim($"{person.Key}:mandat", person.Locator, $"{person.RawName}, {Mandate.ToLower(CultureInfo.InvariantCulture)}, {council.Label}, depuis le {starts}", "mandat")
            { Person = person, Org = council, Title = Mandate, Starts = SourceDate.Parse(starts) };
        if (!string.IsNullOrWhiteSpace(title))
            yield return new Claim($"{person.Key}:fonction:{Names.Label(title)}", person.Locator, $"{person.RawName}, {title}, {council.Label}{(string.IsNullOrWhiteSpace(since) ? "" : $", depuis le {since}")}", Executive)
                { Person = person, Org = council, Title = title, Starts = SourceDate.Parse(since) };
    }
}
