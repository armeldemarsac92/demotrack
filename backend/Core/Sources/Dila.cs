using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Annuaire de l'administration : services de l'État, hiérarchie et personnes en poste.
// Les anciennes éditions disent qui dirigeait quoi avant. Le producteur a changé de format en 2022 et ne nomme les responsables que depuis août 2023.
internal sealed partial class Dila : Source
{
    private const string Root = "https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/";
    private const string Folder = Root + "FluxAnneeCourante/";
    private const string History = Root + "FluxHistorique/";
    internal const string Directory = "dila";
    private const string Service = "http://lannuaire.service-public.fr/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Label = "http://www.w3.org/2000/01/rdf-schema#";
    private static readonly XNamespace Df = "http://www.df.gouv.fr/administration_francaise/annuaire#";

    // Le numéro des deux assemblées dans l'annuaire. Leurs propres fichiers ne se nomment que par leur libellé.
    internal static readonly Identifier Assembly = new("dila", "bffc950d-cc09-4a75-abab-97f7350a05d7");
    internal static readonly Identifier Senate = new("dila", "59003280-8fff-4bc0-b5df-a27299c4d588");
    internal static readonly Identifier EuropeanParliament = new("dila", "185285");

    internal override string Name => Directory;
    internal override string License => "Licence ouverte 2.0 · Service-Public.gouv.fr / DILA";
    internal override int ReaderVersion => 3;

    // La licence demande le nom daté du fichier : l'édition la plus récente du dossier, pas « latest ».
    // Du passé, la première édition de chaque mois suffit : une présence se lit au mois près.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var current = await InAsync(Folder);
        if (current.Length == 0)
            throw new InvalidDataException("Aucune édition dans le dossier de l'annuaire DILA.");
        var past = new List<RemoteFile>();
        foreach (Match year in Years().Matches(await client.GetStringAsync(History, token)))
            past.AddRange(await InAsync(History + year.Groups[1].Value));
        return [current[^1], .. past.Concat(current[..^1]).OrderBy(f => f.PublishedOn).DistinctBy(f => (f.PublishedOn!.Value.Year, f.PublishedOn.Value.Month)).Reverse()];

        async Task<RemoteFile[]> InAsync(string folder) =>
            [.. Editions().Matches(await client.GetStringAsync(folder, token)).DistinctBy(m => m.Value).OrderBy(m => m.Groups[1].Value, StringComparer.Ordinal)
                .Select(m => new RemoteFile("annuaire", folder + m.Value, DateOnly.ParseExact(m.Groups[1].Value, "yyyyMMdd"), Archived: true))];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        return zip.Entries.SingleOrDefault(e => e.Name.EndsWith(".rdf", StringComparison.Ordinal)) is { } rdf ? ReadRdf(rdf).ToArray()
            : ReadJson(zip.Entries.Single(e => e.Name.EndsWith(".json", StringComparison.Ordinal))).ToArray();
    }

    // Jusqu'en 2022 : des services et leur ministère, sans hiérarchie fine ni responsables.
    private static IEnumerable<Row> ReadRdf(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream);
        var nodes = XDocument.Load(reader).Root!.Elements(Rdf + "Description").Select(e => (Id: (string?)e.Attribute(Rdf + "about") ?? "", Node: e))
            .DistinctBy(e => e.Id).ToDictionary(e => e.Id, e => e.Node, StringComparer.Ordinal);
        string? Named(string? id) => id is not null && nodes.TryGetValue(id, out var node) && node.Element(Label + "label")?.Value is { } label
            && string.Join(' ', label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } name ? name : null;

        var organizations = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var (id, node) in nodes.Where(n => OldService().IsMatch(n.Key)))
        {
            if (Named(id) is not { } name)
            {
                yield return new Rejection(id, id, "service sans identifiant ou sans nom");
                continue;
            }
            var organization = new OrgMention(id[Service.Length..], id, name, name)
            {
                Kind = ((string?)node.Element(Df + "codeTypographique")?.Attribute(Rdf + "resource"))?.EndsWith("_2", StringComparison.Ordinal) == true ? "rubrique" : "service",
                Identifiers = [new("dila", id[Service.Length..])],
                Attributes = Attributes(("type", Named((string?)node.Element(Df + "typeService")?.Attribute(Rdf + "resource"))), ("sigle", node.Element(Df + "sigle")?.Value))
            };
            organizations.Add(id, organization);
            yield return organization;
        }

        // Le ministère n'est donné que par son nom : il est retenu quand un seul service le porte.
        var named = organizations.Values.ToLookup(o => o.Label, StringComparer.Ordinal);
        foreach (var (id, organization) in organizations)
            foreach (var reference in nodes[id].Elements(Df + "ministereDeRattachement").Select(e => (string?)e.Attribute(Rdf + "resource")).Distinct())
            {
                var ministry = Named(reference)?.Split("<<")[0].Trim();
                if (ministry is null || named[ministry].ToArray() is not [var above])
                    yield return new Rejection($"{organization.Key}:{reference}", id, "ministère de rattachement sans service correspondant");
                else if (above != organization)
                    yield return new Claim($"{organization.Key}:{above.Key}", id, $"{organization.Label}. Ministère de rattachement : {above.Label}", "ministère") { Org = organization, OtherOrg = above };
            }
    }

    private static IEnumerable<Row> ReadJson(ZipArchiveEntry entry)
    {
        using var json = Parse(entry);
        var services = json.RootElement.GetProperty("service").EnumerateArray().ToArray();

        var organizations = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        for (var i = 0; i < services.Length; i++)
        {
            var service = services[i];
            var locator = $"/service/{i}";
            if (Text(service, "id") is not { } id || Text(service, "nom") is not { } name)
            {
                yield return new Rejection(locator, locator, "service sans identifiant ou sans nom");
                continue;
            }
            // Le SIRET contient le SIREN. S'ils se contredisent, aucun des deux n'est gardé.
            var siret = Digits(Text(service, "siret"), 14);
            var siren = Digits(Text(service, "siren"), 9) ?? siret?[..9];
            if (siret is not null && siret[..9] != siren)
                (siren, siret) = (null, null);
            var organization = new OrgMention(id, locator, name, name)
            {
                Kind = IsDirectory(service) ? "rubrique" : "service",
                // Le numéro d'avant 2022, que les anciennes éditions emploient seul.
                Identifiers = [new("dila", id), .. Text(service, "itm_identifiant") is { } old ? [new("dila", old)] : (Identifier[])[], .. siren is null ? (Identifier[])[] : [new("siren", siren)],
                    .. siret is null ? (Identifier[])[] : [new("siret", siret)]],
                Attributes = Attributes(("type", Text(service, "type_organisme")), ("sigle", Text(service, "sigle")),
                    ("page", Text(service, "url_service_public")), ("anciens_noms", string.Join(" ; ", Strings(service, "ancien_nom"))))
            };
            organizations.Add(id, organization);
            yield return organization;
        }

        for (var i = 0; i < services.Length; i++)
        {
            if (Text(services[i], "id") is not { } id || !organizations.TryGetValue(id, out var organization))
                continue;
            var directory = IsDirectory(services[i]);
            foreach (var (link, j) in Items(services[i], "hierarchie"))
                if (Text(link, "type_hierarchie") == "Service Fils" && Text(link, "service") is { } child && child != id)
                {
                    var locator = $"/service/{i}/hierarchie/{j}";
                    if (organizations.TryGetValue(child, out var below))
                        yield return new Claim($"{id}:{child}", locator, $"{organization.Label} > {below.Label}",
                            directory || below.Kind == "rubrique" ? "classement" : "rattachement") { Org = below, OtherOrg = organization };
                    else
                        yield return new Rejection($"{id}:{child}", locator, "service rattaché absent du fichier");
                }

            foreach (var (assignment, j) in Items(services[i], "affectation_personne"))
            {
                var locator = $"/service/{i}/affectation_personne/{j}";
                assignment.TryGetProperty("personne", out var person);
                var (given, family, title) = (Text(person, "prenom"), Text(person, "nom"), Text(assignment, "fonction"));
                if (given is null || family is null || title is null)
                {
                    yield return new Rejection(locator, locator, given is null && family is null ? "poste sans personne nommée" : "affectation incomplète");
                    continue;
                }
                var (civility, grade) = (Text(person, "civilite"), Text(person, "grade"));
                var acts = Items(person, "texte_reference").Select(t => (Label: Text(t.Item, "libelle"), Url: Text(t.Item, "valeur"))).ToArray();
                var cited = string.Join(' ', acts.Select(a => TextId().Match(a.Url ?? "").Value).Where(t => t != "").Distinct());
                // L'annuaire ne donne pas d'identifiant de personne : la clé désigne une affectation.
                // La date de modification du service n'est pas une date de prise de poste : elle n'est pas lue.
                var key = $"{id}:{Ids.From(given, family, title):N}";
                var excerpt = $"{organization.Label}. {title} : {string.Join(' ', new[] { civility, given, family }.OfType<string>())}"
                    + (grade is null ? "" : $", {grade}") + string.Concat(acts.Select(a => $" ({a.Label ?? a.Url})"));
                var mention = new PersonMention(key, locator, excerpt, $"{given} {family}", given, family)
                {
                    Civility = civility,
                    Attributes = Attributes(("grade", grade), ("textes_cités", cited))
                };
                yield return mention;
                yield return new Claim(key, locator, excerpt, "fonction")
                {
                    Person = mention, Org = organization, Title = title, Attributes = Attributes(("textes_cités", cited), ("page", organization.Attributes.GetValueOrDefault("page")))
                };
            }
        }
    }

    private static bool IsDirectory(JsonElement service) => Text(service, "type_repertoire") == "Répertoire";

    private static string? Digits(string? value, int length) => value?.Length == length && value.All(char.IsAsciiDigit) ? value : null;

    [GeneratedRegex(@"dila_refOrga_admin_Etat_fr_(\d{8})\.zip")]
    private static partial Regex Editions();

    [GeneratedRegex(@"href=""(\d{4}/)""")]
    private static partial Regex Years();

    [GeneratedRegex(@"^http://lannuaire\.service-public\.fr/\d+$")]
    private static partial Regex OldService();

    [GeneratedRegex(@"JORFTEXT\d{12}")]
    private static partial Regex TextId();
}
