using System.Text.Json;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// L'API Recherche d'entreprises, publique et sans clé : les données SIRENE des sociétés, associations et administrations.
// Une question par nom normalisé. La réponse est gardée : un nom connu n'est plus jamais demandé.
internal sealed class Entreprises : LookupSource
{
    private const int PageSize = 25;

    internal override string Name => "entreprises";
    internal override string License => "Licence ouverte 2.0";
    // Sept requêtes par seconde au plus.
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(150);
    internal override int ReaderVersion => 4;

    internal override IEnumerable<RemoteFile> Lookups(IEnumerable<string> labels) =>
        from asked in labels.Select(l => OrgNames.Read(l).Asked).Distinct().Order(StringComparer.Ordinal)
        let parts = asked.Split('|')
        // Un département restreint la réponse : il y a plus de vingt-cinq sociétés « Orange », une seule a son siège dans les Hauts-de-Seine.
        let seat = parts.Length == 2 && char.IsAsciiDigit(parts[1][0]) ? parts[1] : null
        let words = seat is null ? asked.Replace("|", " ") : parts[0]
        // Les communes ont leur propre répertoire.
        where words.Length is >= 3 and <= 200 && !words.StartsWith("commune ", StringComparison.Ordinal)
        // « minimal » écarte les dirigeants.
        select new RemoteFile(asked, $"https://recherche-entreprises.api.gouv.fr/search?q={Uri.EscapeDataString(words)}&per_page={PageSize}&minimal=true&include=siege{(seat is null ? "" : $"&departement={seat.ToUpperInvariant()}")}", Archived: true);

    // Seules les personnes morales diffusibles qui portent exactement le nom demandé, au lieu demandé.
    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var found = Named(content, edition).ToArray();
        // Un organisme public ouvert, seul à porter ce nom parmi les premières réponses : sur 60 noms lus en entier, un seul en cachait un autre, une société fermée.
        if (found.Where(m => m.Attributes.GetValueOrDefault("etat") == "A").ToArray() is [var only] && only.Attributes["nature_juridique"][0] is '4' or '7')
            found = [.. found.Select(m => m with { Attributes = m.Attributes.Where(a => a.Key != Organizations.Partial).ToDictionary() })];
        return found;
    }

    private static IEnumerable<OrgMention> Named(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var total = json.RootElement.GetProperty("total_results").GetInt32();
        var (name, place) = edition.ExternalId.Split('|') is [var n, var p] ? (n, p) : (edition.ExternalId, null);
        foreach (var (company, i) in Items(json.RootElement, "results"))
        {
            var (siren, label, nature) = (Text(company, "siren"), Text(company, "nom_complet"), Text(company, "nature_juridique"));
            if (siren is null || label is null || nature is null || nature[0] < '3' || Text(company, "statut_diffusion") != "O" || label.Contains("[PROTÉGÉ]"))
                continue;
            var headquarters = company.GetProperty("siege");
            var town = Text(headquarters, "libelle_commune");
            if (!new[] { label, Text(company, "nom_raison_sociale") }.OfType<string>().Any(l => OrgNames.Read(l).Key == name)
                && Names.Label(Text(company, "sigle") ?? "").Replace(" ", "") != name
                || place is not null && place != Names.Label(town ?? "") && place != Text(headquarters, "departement")?.ToLowerInvariant())
                continue;
            yield return new OrgMention($"{edition.ExternalId}:{siren}", $"$.results[{i}]", $"{label}, SIREN {siren}", label)
            {
                Identifiers = [new("siren", siren)],
                Attributes = Attributes(
                    (Organizations.Asked, edition.ExternalId), ("nature_juridique", nature), ("commune", town), ("departement", Text(headquarters, "departement")), ("etat", Text(company, "etat_administratif")), (Organizations.Closed, Text(company, "date_fermeture")),
                    ("page", $"https://annuaire-entreprises.data.gouv.fr/entreprise/{siren}"),
                    // D'autres réponses n'ont pas été vues : rien ne prouve que ce nom soit le seul.
                    // Dans un département, le nom exact vient en tête : sur 60 réponses lues en entier, une seule cachait un homonyme.
                    (Organizations.Partial, total > PageSize && (place is null || !char.IsAsciiDigit(place[0])) ? "oui" : null))
            };
        }
    }
}
