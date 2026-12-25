using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Annuaire de l'administration : services de l'État, hiérarchie et personnes en poste.
internal sealed partial class Dila : Source
{
    private const string Folder = "https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/";

    internal override string Name => "dila";
    internal override string License => "Licence ouverte 2.0 · Service-Public.gouv.fr / DILA";
    internal override int ReaderVersion => 1;

    // La licence demande le nom daté du fichier : l'édition la plus récente du dossier, pas « latest ».
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var last = Editions().Matches(await client.GetStringAsync(Folder, token)).MaxBy(m => m.Groups[1].Value, StringComparer.Ordinal)
            ?? throw new InvalidDataException("Aucune édition dans le dossier de l'annuaire DILA.");
        return [new("annuaire", Folder + last.Value, DateOnly.ParseExact(last.Groups[1].Value, "yyyyMMdd"), Archived: true)];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        using var zip = new ZipArchive(copy, ZipArchiveMode.Read);
        using var file = zip.Entries.Single(e => e.Name.EndsWith(".json", StringComparison.Ordinal)).Open();
        using var json = JsonDocument.Parse(file);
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
                Identifiers = [new("dila", id), .. siren is null ? (Identifier[])[] : [new("siren", siren)],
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
                    Person = mention, Org = organization, Title = title, Attributes = Attributes(("textes_cités", cited))
                };
            }
        }
    }

    private static bool IsDirectory(JsonElement service) => Text(service, "type_repertoire") == "Répertoire";

    private static string? Digits(string? value, int length) => value?.Length == length && value.All(char.IsAsciiDigit) ? value : null;

    [GeneratedRegex(@"dila_refOrga_admin_Etat_fr_(\d{8})\.zip")]
    private static partial Regex Editions();

    [GeneratedRegex(@"JORFTEXT\d{12}")]
    private static partial Regex TextId();
}
