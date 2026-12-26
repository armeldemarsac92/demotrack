using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le répertoire des représentants d'intérêts, tenu par la HATVP : qui déclare quelles actions, pour quel client et sur quel sujet.
// Les responsables visés n'y sont que des catégories. Elles restent dans les détails de l'activité : aucune personne n'est dite rencontrée.
internal sealed class Lobbying : Source
{
    internal const string Id = "lobbying";
    internal const string Kind = "action de lobbying";
    internal const string Declarant = "déclarant";
    // Les moyens d'un exercice : la tranche de dépenses et les personnes employées. Une déclaration à part de ses actions.
    internal const string Means = "moyens du lobbying";
    internal const string Spender = "déclarant des moyens";
    internal const string Client = "client";
    internal const string Representative = "représentation d'intérêts";
    // Sépare les valeurs d'une liste dans un détail.
    internal const string Separator = " | ";
    private const string Own = " (en propre)";
    private const string Hidden = "[ND]";

    internal override string Name => Id;
    internal override string License => "Licence ouverte · HATVP";
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("repertoire", "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json")]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        foreach (var (publication, i) in Items(json.RootElement, "publications"))
        {
            var place = $"$.publications[{i}]";
            if (Organization(publication, place) is not { } declarant)
            {
                yield return new Rejection(place, place, "déclarant sans numéro ou sans nom publié");
                continue;
            }
            yield return declarant;
            foreach (var row in ReadPeople(publication, place, declarant).Concat(ReadActivities(publication, place, declarant)))
                yield return row;
        }
    }

    // Le numéro national : SIREN, numéro d'association, ou numéro donné par la HATVP.
    private static OrgMention? Organization(JsonElement item, string place)
    {
        var (authority, number) = (Text(item, "typeIdentifiantNational"), Text(item, "identifiantNational"));
        // Le nom que la HATVP a rétabli, sinon celui de SIRENE, souvent abrégé. SIRENE masque certains indépendants : reste le nom qu'ils publient eux-mêmes.
        var label = new[] { "nomUsageHatvp", "denomination", "nomUsage" }.Select(name => Text(item, name)).FirstOrDefault(name => name?.Contains(Hidden, StringComparison.Ordinal) == false);
        return authority is null || number is null || label is null ? null
            : new($"{authority}:{number}", place, $"{label}, {authority} {number}", label) { Identifiers = [new(authority == "HATVP" ? "hatvp:organisation" : authority.ToLowerInvariant(), number)] };
    }

    private static string Page(OrgMention declarant) => $"https://www.hatvp.fr/fiche-organisation/?organisation={declarant.Identifiers[0].Value}";

    private static IEnumerable<Row> ReadPeople(JsonElement publication, string place, OrgMention declarant)
    {
        var known = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var (list, kind) in new[] { ("dirigeants", "direction"), ("collaborateurs", Representative) })
            foreach (var (person, i) in Items(publication, list))
            {
                var locator = $"{place}.{list}[{i}]";
                var (given, family, title) = (Text(person, "prenom"), Text(person, "nom"), Text(person, "fonction") ?? "Représentant d’intérêts");
                if (given is null || family is null)
                {
                    yield return new Rejection(locator, locator, "personne sans nom complet");
                    continue;
                }
                var excerpt = $"{declarant.Label}. {title} : {Text(person, "civilite")} {given} {family}";
                var key = $"{declarant.Key}:{Ids.From(given, family):N}";
                if (!known.TryGetValue(key, out var mention))
                {
                    known.Add(key, mention = new(key, locator, excerpt, $"{given} {family}", given, family) { Civility = Text(person, "civilite") });
                    yield return mention;
                }
                yield return new Claim($"{key}:{kind}", locator, excerpt, kind)
                {
                    Person = mention, Org = declarant, Title = title, Attributes = Attributes(("page", Page(declarant)))
                };
            }
    }

    private static IEnumerable<Row> ReadActivities(JsonElement publication, string place, OrgMention declarant)
    {
        var clients = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var (client, i) in Items(publication, "clients"))
            if (Organization(client, $"{place}.clients[{i}]") is { } mention)
            {
                clients.TryAdd(Build.Names.Label(Text(client, "denomination")!), mention);
                yield return mention;
            }
        foreach (var (exercise, j) in Items(publication, "exercices"))
        {
            var period = exercise.GetProperty("publicationCourante");
            if (Text(period, "exerciceId") is { } number && Text(period, "montantDepense") is { } spending)
            {
                var (from, to, staff, at) = (SourceDate.Parse(Text(period, "dateDebut")), SourceDate.Parse(Text(period, "dateFin")), Text(period, "nombreSalaries"), $"{place}.exercices[{j}].publicationCourante");
                var means = new Activity($"exercice:{number}", at, $"{declarant.Label}, exercice du {from?.Raw} au {to?.Raw}. Dépenses : {spending}." + (staff is null ? "" : $" Personnes employées : {staff}."), Means, $"Moyens déclarés par {declarant.Label}")
                {
                    Starts = from, Ends = to, Details = Attributes(("dépenses", spending), ("effectif", staff), ("page", Page(declarant)))
                };
                yield return means;
                yield return new Participation($"exercice:{number}:{declarant.Key}", at, declarant.Label, means, Spender) { Org = declarant };
            }
            foreach (var (sheet, k) in Items(period, "activites"))
            {
                var current = sheet.GetProperty("publicationCourante");
                var locator = $"{place}.exercices[{j}].publicationCourante.activites[{k}]";
                if (Text(current, "identifiantFiche") is not { } id || Text(current, "objet") is not { } subject)
                {
                    yield return new Rejection(locator, locator, "fiche sans numéro ou sans objet");
                    continue;
                }
                var actions = Items(current, "actionsRepresentationInteret").Select(a => a.Item).ToArray();
                var served = All(actions, "tiers");
                var activity = new Activity(id, locator, $"{declarant.Label} : {subject}", Kind, subject)
                {
                    // La fiche porte sur un exercice. Le jour de chaque action n'est pas déclaré.
                    Starts = SourceDate.Parse(Text(period, "dateDebut")), Ends = SourceDate.Parse(Text(period, "dateFin")),
                    Details = Attributes(("domaines", Join(current, "domainesIntervention")), ("catégories_visées", Join(actions, "reponsablesPublics")), ("décisions", Join(actions, "decisionsConcernees")),
                        ("actions", Join(actions, "actionsMenees")), ("en_propre", served.Any(t => t.EndsWith(Own, StringComparison.Ordinal)) ? "oui" : null), (AmendementsAssemblee.Signed, AmendementsAssemblee.Digest(served.Append(declarant.Label).Select(t => (t, Client)))), ("page", Page(declarant)))
                };
                yield return activity;
                yield return new Participation($"{id}:{declarant.Key}", locator, declarant.Label, activity, Declarant) { Org = declarant };
                foreach (var name in served.Where(t => !t.EndsWith(Own, StringComparison.Ordinal)).DistinctBy(Build.Names.Label))
                {
                    if (!clients.TryGetValue(Build.Names.Label(name), out var client))
                    {
                        // Un client que le répertoire ne liste plus n'est connu que par son nom.
                        clients.Add(Build.Names.Label(name), client = new($"{declarant.Key}:{Ids.From(Build.Names.Label(name)):N}", locator, name, name));
                        yield return client;
                    }
                    yield return new Participation($"{id}:{client.Key}", locator, name, activity, Client) { Org = client };
                }
            }
        }
    }

    private static string[] All(IEnumerable<JsonElement> items, string list) => [.. items.SelectMany(i => Items(i, list)).Select(v => v.Item.GetString()).OfType<string>().Distinct()];
    private static string? Join(IEnumerable<JsonElement> items, string list) => All(items, list) is { Length: > 0 } values ? string.Join(Separator, values) : null;
    private static string? Join(JsonElement item, string list) => Join([item], list);
}
