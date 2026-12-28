using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le bulletin des annonces commerciales, société par société : celles où quelqu'un déclare un mandat, et les sociétés privées liées à une personne.
// Une annonce confirme une fonction déjà connue. Elle n'ajoute un mandat qu'à une personne déjà liée à cette société.
internal sealed partial class Bodacc : LookupSource
{
    private const int PageSize = 100;

    internal override string Name => "bodacc";
    internal override string License => "Licence ouverte 2.0";
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(100);
    internal override TimeSpan? Renew => TimeSpan.FromDays(90);
    internal override int ReaderVersion => 3;
    internal override string Keeping => MandatsBodacc.Linked;

    internal override string Asking => $"""
        SELECT DISTINCT o.siren FROM {Database.Live}.org o JOIN {Database.Live}.episode e ON e.org_id = o.id
        WHERE o.siren IS NOT NULL AND (o.sector = 'privé' OR e.kind = ANY ('{"{"}{string.Join(',', Notices.Kinds)}{"}"}'))
        """;

    internal override IEnumerable<RemoteFile> Lookups(IEnumerable<string> sirens) =>
        from siren in sirens.Order(StringComparer.Ordinal)
        let query = $"registre=\"{siren}\" and listepersonnes like \"administration\""
        select new RemoteFile(siren, "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records"
            + $"?where={Uri.EscapeDataString(query)}&select=id,dateparution,familleavis,listepersonnes,url_complete&order_by={Uri.EscapeDataString("dateparution desc")}&limit={PageSize}");

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var linked = MandatsBodacc.Load(edition.Kept)[edition.ExternalId].ToArray();
        foreach (var (notice, i) in Items(json.RootElement, "results"))
        {
            // Une procédure collective ne concerne pas ce site.
            if (Text(notice, "id") is not { } id || Text(notice, "listepersonnes") is not { } list || Text(notice, "familleavis") == "collective")
                continue;
            using var people = JsonDocument.Parse(list);
            var company = people.RootElement.TryGetProperty("personne", out var one) ? one : default;
            // Une annonce peut nommer plusieurs sociétés.
            var board = (company.ValueKind == JsonValueKind.Array ? company.EnumerateArray() : new[] { company }.AsEnumerable())
                .FirstOrDefault(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("numeroImmatriculation", out var number)
                    && Text(number, "numeroIdentification")?.Replace(" ", "") == edition.ExternalId);
            if (board.ValueKind != JsonValueKind.Object || Text(board, "administration") is not { } written)
                continue;
            var place = $"$.results[{i}].listepersonnes";
            var text = Private().Replace(written, " ").Trim();
            if (text.Contains('Ã'))
            {
                yield return new Rejection(id, place, "texte mal encodé par la source");
                continue;
            }
            var attributes = Attributes(("siren", edition.ExternalId), ("publié_le", Text(notice, "dateparution")), ("page", Text(notice, "url_complete")));
            yield return new Claim($"{id}:{edition.ExternalId}", place, text, Notices.Kind) { Attributes = attributes };
            foreach (var row in MandatsBodacc.Write(id, place, edition.ExternalId, Text(board, "denomination") ?? edition.ExternalId, text, attributes, linked))
                yield return row;
        }
    }

    private const string Role = "(?:Administrat|Président|Vice-président|Directeur|Directrice|Membre|Commissaire|Gérant|Représentant|Censeur|Secrétaire|Contrôleur|Liquidateur|Associé)";

    // La naissance, la nationalité et l'adresse d'un dirigeant ne sont jamais gardées. On coupe jusqu'à la fonction suivante, ou jusqu'au bout.
    [GeneratedRegex($"""
        [\s,]*(?:\b(?i:n[ée]+\s*(?:\(\s*e\s*\))?\s*l[eé]\s+\d|(?:de\s+)?nationalit|demeurant|domicili|adresse\b|\d+\s*(?:bis|ter)?\s*,?\s*(?:rue|r|avenue|av|boulevard|bd|place|quai|allée|impasse|chemin|che|route|villa|cours)\b\.?\s)).*?
        (?=;|\z|,\s*(?:nomination|modification|{Role})|\s(?:nomination\s+d|modification\s+(?:d|le\s)|en\s+fonction\s+le\s|{Role}[a-zà-ÿ]*(?:[\s-][a-zà-ÿ'’]+)*\s*:))
        """, RegexOptions.Singleline | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    internal static partial Regex Private();
}
