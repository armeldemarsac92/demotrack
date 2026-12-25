using System.Globalization;
using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les comptes annuels déposés par les associations et fondations, au Journal officiel des associations.
// Un dépôt prouve que l'organisme existait à la clôture de l'exercice, et sous quel nom. Les montants ne sont pas lus.
internal sealed class ComptesAssociations : Source
{
    internal override string Name => "comptes-associations";
    internal override string License => "Licence ouverte 2.0 · DILA, Journal officiel des associations";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 1;
    internal override string Keeping => "SELECT DISTINCT i->>'value' FROM core.org_mention m, jsonb_array_elements(m.identifiers) i WHERE i->>'authority' = 'siren' AND m.label <> ''";

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>(
        [new("dca", "https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/jo_associations/exports/json"
            + "?where=source%3D%22dca%22&select=id%2Ctitre%2Cdca_siren%2Cdca_datecloture%2Cdca_rectificatif_version%2Cdateparution&order_by=id")]);

    // Un dépôt corrigé remplace le précédent pour le même exercice.
    internal override IEnumerable<Row> Read(Stream content, Edition edition) => Deposit.Rows(JsonArray.Read(content).Select((entry, index) => ReadOne(entry, index, edition.Kept)).OfType<(int Version, Deposit Deposit)>()
        .OrderBy(d => d.Version).ThenBy(d => d.Deposit.Published, StringComparer.Ordinal).ThenBy(d => d.Deposit.Page, StringComparer.Ordinal).Select(d => d.Deposit));

    private static (int Version, Deposit Deposit)? ReadOne(JsonElement entry, int index, IReadOnlySet<string> kept) =>
        Text(entry, "dca_siren") is { } siren && kept.Contains(siren) && Text(entry, "titre") is { } name && SourceDate.Parse(Text(entry, "dca_datecloture")) is { Value: not null } closed && Text(entry, "id") is { } id
            ? (int.Parse(Text(entry, "dca_rectificatif_version") ?? "0", CultureInfo.InvariantCulture), new(siren, name, closed, Text(entry, "dateparution"), $"dépôt {index + 1}, {id}",
                $"https://www.journal-officiel.gouv.fr/pages/associations-detail-annonce/?q.id=id:{id}")) : null;
}

internal sealed record Deposit(string Siren, string Name, SourceDate Closed, string? Published, string Place, string Page)
{
    internal const string Kind = "dépôt de comptes";
    internal const string Depositor = "déposant";
    internal const string Cancelled = "annulé";

    internal bool Withdrawn { get; init; }

    // Une ligne par exercice : le dernier dépôt lu l'emporte. Un dépôt annulé garde sa ligne, qui remplace celle d'une lecture précédente.
    internal static IEnumerable<Row> Rows(IEnumerable<Deposit> deposits)
    {
        var organizations = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var deposit in deposits.GroupBy(d => (d.Siren, d.Closed.Value)).Select(g => g.LastOrDefault(d => !d.Withdrawn) ?? g.Last()))
        {
            var text = $"{deposit.Name}, SIREN {deposit.Siren}, comptes de l'exercice clos le {deposit.Closed.Value:dd/MM/yyyy}";
            // Le nom reste dans le dépôt : il ne crée pas de fiche et n'en renomme aucune.
            if (!organizations.TryGetValue(deposit.Siren, out var organization))
            {
                organizations.Add(deposit.Siren, organization = new($"SIREN:{deposit.Siren}", deposit.Place, text, "") { Identifiers = [new("siren", deposit.Siren)] });
                yield return organization;
            }
            var key = $"{deposit.Siren}:{deposit.Closed.Value:yyyy-MM-dd}";
            var activity = new Activity(key, deposit.Place, text, Kind, deposit.Name)
            {
                Starts = deposit.Closed, Status = deposit.Withdrawn ? Cancelled : null,
                Details = new Dictionary<string, string>(new[] { ("page", (string?)deposit.Page), ("publié_le", deposit.Published) }.Where(d => d.Item2 is not null).Select(d => KeyValuePair.Create(d.Item1, d.Item2!)))
            };
            yield return activity;
            yield return new Participation($"{key}:{Depositor}", deposit.Place, text, activity, Depositor) { Org = organization };
        }
    }
}
