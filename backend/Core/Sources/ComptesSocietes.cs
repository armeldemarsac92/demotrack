using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les comptes annuels déposés au greffe, société par société, d'après le bulletin des annonces commerciales.
// La liste des sociétés vient des fiches : celles dont la forme juridique oblige à s'inscrire au registre du commerce.
internal sealed class ComptesSocietes : LookupSource
{
    private const int PageSize = 100;

    internal override string Name => "comptes-societes";
    internal override string License => "Licence ouverte 2.0 · DILA, BODACC";
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(100);
    internal override TimeSpan? Renew => TimeSpan.FromDays(180);
    internal override int ReaderVersion => 1;

    // 5 et 6 : les sociétés commerciales, civiles et les groupements, dans la nomenclature de l'Insee.
    internal override string Asking => $"""
        SELECT DISTINCT o.siren FROM {Database.Live}.org o JOIN {Database.Live}.org_member k ON k.org_id = o.id JOIN core.org_mention m ON m.id = k.mention_id
        WHERE o.siren IS NOT NULL AND left(m.attributes->>'nature_juridique', 1) IN ('5', '6')
        """;

    internal override IEnumerable<RemoteFile> Lookups(IEnumerable<string> sirens) =>
        from siren in sirens.Order(StringComparer.Ordinal)
        select new RemoteFile(siren, "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records"
            + $"?where={Uri.EscapeDataString($"registre=\"{siren}\" and familleavis=\"dpc\"")}&select=id,parution,numeroannonce,typeavis,dateparution,listepersonnes,depot,parutionavisprecedent,url_complete"
            + $"&order_by={Uri.EscapeDataString("dateparution desc")}&limit={PageSize}");

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var notices = Items(json.RootElement, "results").ToArray();
        // Une annulation ne prouve rien elle-même : elle annule l'avis qu'elle cite.
        var cancelled = notices.Where(n => Text(n.Item, "typeavis") == "annulation").Select(n => Inner(n.Item, "parutionavisprecedent", p => (Text(p, "numeroParution"), Text(p, "numeroAnnonce")))).ToHashSet();
        return Deposit.Rows([.. from notice in notices
            where Text(notice.Item, "typeavis") != "annulation"
            let name = Inner(notice.Item, "listepersonnes", p => Company(p, edition.ExternalId))
            let closed = SourceDate.Parse(Inner(notice.Item, "depot", d => Text(d, "dateCloture")))
            where name is not null && closed?.Value is not null
            orderby Text(notice.Item, "dateparution"), Text(notice.Item, "id")
            select new Deposit(edition.ExternalId, name, closed, Text(notice.Item, "dateparution"), $"$.results[{notice.Index}]", Text(notice.Item, "url_complete")!)
                { Withdrawn = cancelled.Contains((Text(notice.Item, "parution"), Text(notice.Item, "numeroannonce"))) }]);
    }

    // Une personne physique qui dépose des comptes n'est pas lue.
    private static string? Company(JsonElement people, string siren) => people.TryGetProperty("personne", out var one) && one.ValueKind == JsonValueKind.Object && Text(one, "typePersonne") == "pm"
        && one.TryGetProperty("numeroImmatriculation", out var number) && Text(number, "numeroIdentification")?.Replace(" ", "") == siren ? Text(one, "denomination") : null;

    // Certains champs sont du JSON écrit dans une chaîne.
    private static T? Inner<T>(JsonElement notice, string name, Func<JsonElement, T?> read)
    {
        if (Text(notice, name) is not { } text)
            return default;
        using var json = JsonDocument.Parse(text);
        return read(json.RootElement);
    }
}
