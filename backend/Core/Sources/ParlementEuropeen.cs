using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les eurodéputés élus en France, actuels et anciens : mandats, fonctions au Parlement, groupes, commissions et délégations.
// Les coordonnées, le lieu de naissance, l'appartenance à un parti national ou à un intergroupe, qui n'est pas un organe du Parlement, ne sont pas lus.
internal sealed class ParlementEuropeen : Source
{
    private const string Api = "https://data.europarl.europa.eu/api/v2/";
    private const string Format = "?format=application%2Fld%2Bjson";
    private const string Bodies = "organes";
    internal const string Group = "EU_POLITICAL_GROUP";
    // La fiche d'un élu dit « INTERGROUPS », la liste des organes « WORKING_GROUP ».
    private static readonly string[] Unofficial = ["NATIONAL_POLITICAL_GROUP", "INTERGROUPS", "WORKING_GROUP"];

    // Les réunions communes à plusieurs commissions et les parlements nationaux ne sont pas des organes où siège un eurodéputé.
    private static readonly string[] Skipped = [.. Unofficial, "COMMITTEE_PARLIAMENTARY_JOINT", "NATIONAL_CHAMBER"];

    private static readonly (string, string?) International = ("secteur", "international");

    // Une adresse demande plusieurs numéros : le Parlement limite le nombre de requêtes, pas leur taille.
    private const int PeopleAtOnce = 50, BodiesAtOnce = 100;

    // La fonction, telle que le Parlement la code.
    private static readonly Dictionary<string, string> Roles = new()
    {
        ["MEMBER"] = "Membre", ["MEMBER_SUBSTITUTE"] = "Membre suppléant", ["MEMBER_BUREAU"] = "Membre du bureau", ["ALLY"] = "Apparenté",
        ["CHAIR"] = "Président", ["PRESIDENT"] = "Président", ["CHAIR_CO"] = "Coprésident",
        ["CHAIR_VICE"] = "Vice-président", ["PRESIDENT_VICE"] = "Vice-président", ["CHAIR_VICE_FIRST"] = "Premier vice-président", ["CHAIR_VICE_BUREAU"] = "Vice-président du bureau",
        ["SECRETARY_BUREAU"] = "Secrétaire du bureau", ["TREASURER"] = "Trésorier", ["TREASURER_CO"] = "Cotrésorier", ["QUAESTOR"] = "Questeur"
    };

    internal override string Name => "parlement-europeen";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var people = await NumbersAsync("meps" + Format + "&country-of-representation=FR&offset=0&limit=5000", _ => true);
        var bodies = await NumbersAsync("corporate-bodies" + Format + "&offset=0&limit=20000", b => !Skipped.Contains(Last(b, "classification")));
        return [.. Files("deputes", "meps", people, PeopleAtOnce, ""), .. Files(Bodies, "corporate-bodies", bodies, BodiesAtOnce, "&language=fr")];

        // Par numéro croissant : un nouvel élu ne change que le dernier fichier.
        async Task<string[]> NumbersAsync(string query, Func<JsonElement, bool> wanted)
        {
            await using var list = await client.GetStreamAsync(Api + query, token);
            using var json = await JsonDocument.ParseAsync(list, cancellationToken: token);
            return [.. Items(json.RootElement, "data").Where(i => wanted(i.Item)).Select(i => Text(i.Item, "identifier")!).OrderBy(id => id.Length).ThenBy(id => id, StringComparer.Ordinal)];
        }

        static IEnumerable<RemoteFile> Files(string name, string path, string[] numbers, int size, string more) =>
            numbers.Chunk(size).Select((part, i) => new RemoteFile($"{name}-{i + 1}", $"{Api}{path}/{string.Join(',', part)}{Format}{more}"));
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var read = Items(json.RootElement, "data").Select(i => (i.Item, Place: $"$.data[{i.Index}]"));
        return [.. edition.ExternalId.StartsWith(Bodies, StringComparison.Ordinal) ? read.Select(b => Body(b.Item, b.Place)) : People(read)];
    }

    // Un organe change de numéro à chaque législature. Le Parlement relie les versions récentes ; le nom exact relie les anciennes.
    // Le sigle ne vaut rien : « C02 » a désigné l'agriculture, puis les affaires juridiques.
    private static Row Body(JsonElement body, string place)
    {
        if (Text(body, "identifier") is not { } id || !body.TryGetProperty("prefLabel", out var names) || Text(names, "fr") is not { } name)
            return new Rejection(place, place, "organe sans nom français");
        var sort = Last(body, "classification");
        // Le Parlement donne le numéro de l'organe permanent, ou sa fiche entière.
        var lasting = body.TryGetProperty("isVersionOf", out var whole) && whole.ValueKind == JsonValueKind.Object ? Last(whole, "id") : Last(body, "isVersionOf");
        return new OrgMention($"organe:{id}", place, $"{name}, organe {id}", name)
        {
            Kind = "organe parlementaire", Attributes = Attributes(International, ("type", sort), ("depuis", body.TryGetProperty("temporal", out var term) ? Text(term, "startDate") : null)),
            Identifiers = [Organ(id), .. lasting is null ? [] : new[] { Organ(lasting) }, Organ($"{sort}:{name.ToLowerInvariant()}")]
        };
    }

    private static IEnumerable<Row> People(IEnumerable<(JsonElement Item, string Place)> people)
    {
        var parliament = new OrgMention("parlement-europeen", "$.data", "Parlement européen", "Parlement européen") { Kind = "assemblée", Identifiers = [Dila.EuropeanParliament], Attributes = Attributes(International) };
        yield return parliament;
        var bodies = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var (person, place) in people)
        {
            if (Text(person, "identifier") is not { } id || Text(person, "givenName") is not { } given || Text(person, "familyName") is not { } family)
            {
                yield return new Rejection(place, place, "eurodéputé sans numéro ou sans nom");
                continue;
            }
            var mention = new PersonMention(id, place, $"{given} {family}, eurodéputé n° {id}", $"{given} {family}", given, family)
            {
                Civility = Last(person, "hasHonorificPrefix") switch { "MR" => "M.", "MS" or "MRS" => "Mme", _ => null }, Birth = Text(person, "bday"),
                Identifiers = [new("europarl", id)], Attributes = Attributes(("page", $"https://www.europarl.europa.eu/meps/fr/{id}"))
            };
            yield return mention;
            foreach (var (held, i) in Items(person, "hasMembership"))
            {
                var at = $"{place}.hasMembership[{i}]";
                var (sort, role, number) = (Last(held, "membershipClassification"), Last(held, "role"), Last(held, "organization"));
                // Chaque mandat est donné deux fois : comme mandat, puis comme appartenance au Parlement.
                if (sort == "EU_INSTITUTION" && role == "MEMBER")
                    continue;
                var mandate = role == "MEMBER_PARLIAMENT";
                if (Unofficial.Contains(sort) || number is null || !mandate && !Roles.ContainsKey(role ?? ""))
                {
                    yield return new Rejection(at, at, Unofficial.Contains(sort) ? "parti national ou intergroupe, non lu" : number is null ? "appartenance sans organe" : "fonction sans intitulé");
                    continue;
                }
                var organization = mandate || sort == "EU_INSTITUTION" ? parliament : bodies.GetValueOrDefault(number);
                // Ce fichier ne donne que le numéro de l'organe. Son nom vient du fichier des organes.
                if (organization is null)
                    yield return bodies[number] = organization = new($"cité:{number}", at, $"organe {number}", "") { Identifiers = [Organ(number)] };
                var period = held.TryGetProperty("memberDuring", out var during) ? during : default;
                var (from, to) = (SourceDate.Parse(Text(period, "startDate")), SourceDate.Parse(Text(period, "endDate")));
                var title = mandate ? "Député européen" : Roles[role!];
                yield return new Claim(Text(held, "identifier") ?? $"{id}:{i}", at, $"{mention.RawName}. {title}, {organization.Excerpt}" + (from is null ? "" : $", depuis le {from.Raw}") + (to is null ? "" : $", jusqu'au {to.Raw}"),
                    mandate ? "mandat" : "fonction parlementaire") { Person = mention, Org = organization, Title = title, Starts = from, Ends = to };
            }
        }
    }

    private static Identifier Organ(string value) => new("europarl:organe", value);

    // « def/ep-roles/CHAIR » : seul le dernier mot compte.
    private static string? Last(JsonElement element, string name) => Text(element, name)?.Split('/')[^1];
}
