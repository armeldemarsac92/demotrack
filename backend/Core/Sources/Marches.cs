using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les données essentielles de la commande publique : qui a passé quel marché, avec qui, pour quel montant et avec quelles modifications.
// Les fichiers récents ne nomment ni l'acheteur ni le titulaire : ils n'en donnent que le numéro SIRET.
internal sealed partial class Marches : Source
{
    internal const string Id = "marches";
    internal const string Kind = "marché";
    internal const string Buyer = "acheteur";
    internal const string Holder = "titulaire";
    internal const string Changes = "modifications";
    private const string Unreadable = "illisible";

    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal override string Name => Id;
    internal override string License => "Licence ouverte · Ministères économiques et financiers";
    // Trois gigaoctets : une lecture par semaine suffit.
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 1;

    // Le fichier d'une année réunit ses fichiers mensuels. Celui de 2019 réunit tous les marchés de l'ancien format, jusqu'en 2023.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var dataset = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides/", token));
        RemoteFile[] files = [.. from file in Items(dataset.RootElement, "resources")
            let year = Yearly().Match(Text(file.Item, "title") ?? "")
            where year.Success
            select new RemoteFile(year.Groups["year"].Value, Text(file.Item, "url")!, DateOnly.ParseExact(Text(file.Item, "last_modified")![..10], "yyyy-MM-dd", CultureInfo.InvariantCulture))];
        return files.Length > 0 ? files : throw new InvalidDataException("Aucun fichier annuel de marchés publics.");
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        // Deux lectures : la première retient la dernière publication de chaque marché, la seconde la rend.
        using var file = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        content.CopyTo(file);
        var latest = new Dictionary<string, (string Published, int Index)>(StringComparer.Ordinal);
        foreach (var (contract, index) in JsonArray.Read(Rewound(file)).Select((c, i) => (c, i)))
            if (KeyOf(contract) is { } key && (Text(contract, "datePublicationDonnees") ?? "") is var published
                && (!latest.TryGetValue(key, out var known) || string.CompareOrdinal(published, known.Published) >= 0))
                latest[key] = (published, index);

        var organizations = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var (contract, index) in JsonArray.Read(Rewound(file)).Select((c, i) => (c, i)))
        {
            var place = $"marché {index + 1}, n° {Text(contract, "id")}";
            if (KeyOf(contract) is not { } key || Text(contract, "objet") is not { } subject)
            {
                yield return new Rejection(place, place, "marché sans numéro, sans acheteur ou sans objet");
                continue;
            }
            if (latest[key].Index != index)
            {
                yield return new Rejection(place, place, "marché publié de nouveau dans le même fichier");
                continue;
            }
            var amount = Number(contract, "montant");
            var activity = new Activity(key, place, $"{subject}. Marché n° {Text(contract, "id")}, notifié le {Text(contract, "dateNotification")}, {Text(contract, "montant")} €", Kind, subject)
            {
                Starts = SourceDate.Parse(Text(contract, "dateNotification")), Amount = amount,
                Details = Attributes(("numéro", Text(contract, "id")), ("nature", Text(contract, "nature")), ("procédure", Text(contract, "procedure")), ("durée_mois", Text(contract, "dureeMois")),
                    (Changes, ReadChanges(contract)))
            };
            yield return activity;
            foreach (var (role, number, scheme, name) in Holders(contract).Select(h => (Holder, h.Number, h.Scheme, h.Name)).Prepend((Buyer, BuyerOf(contract)!, "SIRET", NameOf(contract))))
            {
                // Certains écrivent un nom ou une adresse à la place du numéro : ils ne sont pas repris.
                var published = Readable().IsMatch(number) ? $"{scheme}:{number}" : $"{scheme}:{Unreadable}";
                if (!organizations.TryGetValue(published, out var organization))
                {
                    organizations.Add(published, organization = new(published, place, $"{role}, {published.Replace(':', ' ')}", "")
                    {
                        // Un numéro faux ne désigne personne : son début ne suffit pas à reconnaître l'entreprise.
                        Identifiers = scheme == "SIRET" && BusinessNumbers.IsSiret(number) ? [new("siret", number), new("siren", number[..9])] : []
                    });
                    yield return organization;
                }
                yield return new Participation($"{key}:{role}:{organization.Key}", place, $"{role} : {name ?? published.Replace(':', ' ')}", activity, role) { Org = organization, Value = name };
            }
        }
    }

    private static FileStream Rewound(FileStream file)
    {
        file.Position = 0;
        return file;
    }

    private static string? BuyerOf(JsonElement contract) => Digits(contract.TryGetProperty("acheteur", out var buyer) ? Text(buyer, "id") : Text(contract, "acheteur.id"));
    private static string? NameOf(JsonElement contract) => contract.TryGetProperty("acheteur", out var buyer) ? Text(buyer, "nom") : Text(contract, "acheteur.nom");

    // Des acheteurs réemploient le même numéro pour des marchés différents : le titulaire et l'objet les distinguent.
    private static string? KeyOf(JsonElement contract) => BuyerOf(contract) is { } buyer && Text(contract, "id") is { } number
        ? $"{buyer}:{number}:{Ids.From(Names.Label(Text(contract, "objet") ?? "").Replace(" ", ""), string.Join(' ', Holders(contract).Select(h => h.Number).Order(StringComparer.Ordinal))):N}" : null;

    // Selon l'année, « titulaires » est une liste ou un seul objet, et chaque titulaire est à nu ou sous la clé « titulaire ».
    private static IEnumerable<(string Number, string Scheme, string? Name)> Holders(JsonElement contract) => (from item in Each(contract, "titulaires")
        from holder in item.ValueKind == JsonValueKind.Object && item.TryGetProperty("titulaire", out _) ? Each(item, "titulaire") : [item]
        let number = Digits(Text(holder, "id"))
        where number is not null
        select (number, Text(holder, "typeIdentifiant") ?? "sans type", Text(holder, "denominationSociale"))).DistinctBy(h => (h.number, h.Item2));

    private static IEnumerable<JsonElement> Each(JsonElement element, string name) => element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) ? []
        : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : value.ValueKind == JsonValueKind.Object ? [value] : [];

    private static string? Digits(string? number) => number?.Replace(" ", "") is { Length: > 0 } text ? text : null;

    private static decimal? Number(JsonElement contract, string name) => decimal.TryParse(Text(contract, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    // Telles que publiées : seule la valeur modifiée est donnée.
    private static string? ReadChanges(JsonElement contract)
    {
        var changes = Each(contract, "modifications").Select(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("modification", out var inner) ? inner : m)
            .Select(m => new ContractChange(Text(m, "dateNotificationModification"), Text(m, "objetModification"), Text(m, "montant"), Text(m, "dureeMois"),
                string.Join(", ", Holders(m).Select(h => h.Number).Where(n => Readable().IsMatch(n)).Except(Holders(contract).Select(h => h.Number))) is { Length: > 0 } added ? added : null)).Where(c => c != new ContractChange(null, null, null, null, null)).ToArray();
        return changes.Length == 0 ? null : JsonSerializer.Serialize(changes, Plain);
    }

    [GeneratedRegex("^[A-Z]{0,4}[0-9.]{6,}[A-Z0-9]?$")]
    private static partial Regex Readable();

    [GeneratedRegex(@"^decp-(?<year>20\d\d)\.json$")]
    private static partial Regex Yearly();
}

// Holders : les titulaires que la modification ajoute.
internal sealed record ContractChange(string? Date, string? Subject, string? Amount, string? Months, string? Holders);
