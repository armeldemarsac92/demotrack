using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Députés, ministres et collaborateurs, depuis la XIe législature. Les deux fichiers partagent les mêmes identifiants
// et la même lecture : un acteur présent dans les deux donne une seule mention.
internal sealed class Assemblee : Source
{
    private const string Folder = "https://data.assemblee-nationale.fr/static/openData/repository/17/amo/";

    // Le type d'un groupe politique, dans les attributs de l'organisme.
    internal const string Group = "GP";

    internal override string Name => "assemblee";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 7;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>(
        [
            new("AMO20", Folder + "deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip"),
            new("AMO30", Folder + "tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip")
        ]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var bodies = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("json/organe/", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            var body = json.RootElement.GetProperty("organe");
            if (Text(body, "uid") is { } id && Text(body, "libelle") is { } label)
                bodies.Add(id, Body(id, Text(body, "codeType"), label, $"{entry.FullName}#/organe"));
        }

        var written = new HashSet<OrgMention>();
        var people = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        var substitutes = new List<(string Id, string Mandate, string Place, string Holder, OrgMention Assembly, string? Starts, string? Ends)>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("json/acteur/", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            foreach (var row in ReadActor(json.RootElement.GetProperty("acteur"), $"{entry.FullName}#/acteur", bodies))
            {
                if (row is Claim { Org: { } body } && written.Add(body))
                    yield return body;
                if (row is PersonMention { Identifiers: [{ Authority: "assemblee" } id, ..] } person)
                    people.TryAdd(id.Value, person);
                yield return row;
            }
            substitutes.AddRange(ReadSubstitutes(json.RootElement.GetProperty("acteur"), $"{entry.FullName}#/acteur", bodies));
        }
        // Le fichier ne donne que le numéro d'un suppléant. Son nom n'est connu que s'il a siégé.
        foreach (var (id, mandate, place, holder, assembly, starts, ends) in substitutes)
            yield return !people.TryGetValue(id, out var person) ? new Rejection($"{mandate}:{id}", place, "suppléant sans nom dans le fichier")
                : new Claim($"{mandate}:suppléant:{id}", place, $"{person.RawName} ({id}). Suppléant de {holder}, {assembly.Label}{(starts is null ? "" : $", depuis le {starts}")}{(ends is null ? "" : $", jusqu'au {ends}")}", "suppléance")
                {
                    Person = person, Org = assembly, Title = "Suppléant", Starts = SourceDate.Parse(starts), Ends = SourceDate.Parse(ends)
                };
    }

    private static IEnumerable<(string, string, string, string, OrgMention, string?, string?)> ReadSubstitutes(JsonElement actor, string locator, Dictionary<string, OrgMention> bodies)
    {
        if (Text(actor.GetProperty("uid"), "#text") is not { } holder || Child(actor, "etatCivil", "ident") is not { } civil)
            yield break;
        foreach (var (mandate, place) in Each(Child(actor, "mandats", "mandat"), $"{locator}/mandats/mandat"))
            if (Text(mandate, "typeOrgane") == "ASSEMBLEE" && Text(Child(mandate, "organes") ?? default, "organeRef") is { } body && bodies.TryGetValue(body, out var assembly))
                foreach (var (substitute, at) in Each(Child(mandate, "suppleants", "suppleant"), $"{place}/suppleants/suppleant"))
                    if (Text(substitute, "suppleantRef") is { } id)
                        yield return (id, $"{holder}:{Text(mandate, "uid")}", at, $"{Text(civil, "prenom")} {Text(civil, "nom")}", assembly, Text(substitute, "dateDebut"), Text(substitute, "dateFin"));
    }

    // « Les Républicains » est aussi le nom d'un parti : la fiche du groupe dit qu'elle est un groupe (#659). Les élus sans groupe n'en forment pas un.
    internal static string GroupName(string label) => label.StartsWith("Groupe", StringComparison.OrdinalIgnoreCase) || label.Contains("inscrit", StringComparison.OrdinalIgnoreCase) || label.Contains("aucun groupe", StringComparison.OrdinalIgnoreCase) ? label : $"Groupe {label}";

    // Chaque législature a sa propre « Assemblée nationale » : une seule fiche les réunit.
    internal static OrgMention Body(string id, string? type, string label, string locator) => type switch
    {
        "ASSEMBLEE" => new("assemblee-nationale", locator, "Assemblée nationale", "Assemblée nationale") { Kind = "assemblée", Identifiers = [Dila.Assembly] },
        "SENAT" => new("senat", locator, "Sénat", "Sénat") { Kind = "assemblée", Identifiers = [Dila.Senate] },
        _ => new(id, locator, label, type == Group ? GroupName(label) : label)
        {
            Kind = type == "MINISTERE" ? "ministère" : "organe parlementaire", Identifiers = [new("assemblee:organe", id)],
            Attributes = Attributes(("type", type))
        }
    };

    private static IEnumerable<Row> ReadActor(JsonElement actor, string locator, Dictionary<string, OrgMention> bodies)
    {
        var civil = actor.GetProperty("etatCivil").GetProperty("ident");
        if (Text(actor.GetProperty("uid"), "#text") is not { } id || Text(civil, "prenom") is not { } given || Text(civil, "nom") is not { } family)
        {
            yield return new Rejection(locator, locator, "acteur sans identifiant ou sans nom");
            yield break;
        }

        var name = $"{given} {family}";
        const string hatvp = "https://www.hatvp.fr/pages_nominatives/";
        var page = Text(actor, "uri_hatvp") is { } url && url.StartsWith(hatvp, StringComparison.Ordinal) ? url[hatvp.Length..].Trim('/') : null;
        var person = new PersonMention(id, $"{locator}/etatCivil/ident", $"{Text(civil, "civ")} {name}".Trim(), name, given, family)
        {
            Civility = Text(civil, "civ"),
            Birth = Child(actor, "etatCivil", "infoNaissance") is { } birth ? Text(birth, "dateNais") : null,
            Identifiers = [new("assemblee", id), .. string.IsNullOrEmpty(page) ? (Identifier[])[] : [new("hatvp:page", page)]],
            Attributes = Attributes(("profession", Child(actor, "profession") is { } profession ? Text(profession, "libelleCourant") : null),
                // Seuls les députés, actuels ou anciens, ont une page.
                ("page", Each(Child(actor, "mandats", "mandat"), "").Any(m => Text(m.Item1, "typeOrgane") == "ASSEMBLEE") ? $"https://www.assemblee-nationale.fr/dyn/deputes/{id}" : null),
                // Un ministre l'est depuis la date du décret qui le nomme.
                ("textes_cités", string.Join(' ', Each(Child(actor, "mandats", "mandat"), "").Where(m => Text(m.Item1, "typeOrgane") == "MINISTERE").Select(m => Text(m.Item1, "dateDebut")).OfType<string>().Distinct().Order(StringComparer.Ordinal).Select(JorfRows.GovernmentOf))))
        };
        yield return person;

        foreach (var (mandate, place) in Each(Child(actor, "mandats", "mandat"), $"{locator}/mandats/mandat"))
        {
            var type = Text(mandate, "typeOrgane");
            var mandateId = $"{id}:{Text(mandate, "uid")}";
            if (Refused(type) is { } reason)
            {
                yield return new Rejection(mandateId, place, reason);
                continue;
            }
            foreach (var (reference, _) in Each(Child(mandate, "organes", "organeRef"), place))
            {
                if (!bodies.TryGetValue(reference.ToString(), out var body))
                {
                    yield return new Rejection(mandateId, place, "organe absent du fichier");
                    continue;
                }
                var quality = Text(mandate.GetProperty("infosQualite"), "libQualite");
                var title = (type, quality) switch
                {
                    ("ASSEMBLEE", null or "membre") => "Député",
                    ("SENAT", _) => "Sénateur",
                    (_, null or "membre") => "Membre",
                    _ => quality
                };
                var (starts, ends) = (Text(mandate, "dateDebut"), Text(mandate, "dateFin"));
                var term = Child(mandate, "mandature") ?? default;
                var (entry, exit) = (Text(Child(mandate, "election") ?? default, "causeMandat"), Text(term, "causeFin"));
                // Un remplaçant est inscrit à la date de l'élection générale : son mandat commence le jour où il entre en fonction.
                if (entry != "élections générales" && Text(term, "datePriseFonction") is { } seated && string.CompareOrdinal(seated, starts) > 0)
                    starts = seated;
                var seatPlace = Child(mandate, "election", "lieu");
                var seat = seatPlace is { } where && Text(where, "departement") is { } department
                    ? $"{department}, circonscription {Text(where, "numCirco")}" : null;
                yield return new Claim($"{mandateId}:{reference}", place,
                    $"{name}. {title}, {body.Label}{(starts is null ? "" : $", depuis le {starts}")}{Reason(entry)}{(ends is null ? "" : $", jusqu'au {ends}")}{Reason(exit)}",
                    type is "ASSEMBLEE" or "SENAT" ? "mandat" : type == "MINISTERE" ? "fonction gouvernementale" : "fonction parlementaire")
                {
                    Person = person, Org = body, Title = title, Starts = SourceDate.Parse(starts), Ends = SourceDate.Parse(ends),
                    Attributes = Attributes(("législature", Text(mandate, "legislature")), ("circonscription", seat))
                };
                if (type == "ASSEMBLEE")
                    foreach (var row in ReadStaff(mandate, place, mandateId, person, body))
                        yield return row;
            }
        }
    }

    internal static string Reason(string? cause) => cause is null ? "" : $" ({char.ToLowerInvariant(cause[0])}{cause[1..]})";

    private static IEnumerable<Row> ReadStaff(JsonElement mandate, string locator, string mandateId, PersonMention employer, OrgMention assembly)
    {
        foreach (var (staff, place) in Each(Child(mandate, "collaborateurs", "collaborateur"), $"{locator}/collaborateurs/collaborateur"))
        {
            if (Text(staff, "prenom") is not { } given || Text(staff, "nom") is not { } family)
            {
                yield return new Rejection(mandateId, place, "collaborateur sans nom");
                continue;
            }
            var key = $"{Ids.From(given, family):N}";
            var excerpt = $"{given} {family}. Collaborateur de {employer.RawName}, Assemblée nationale";
            // La source ne donne pas d'identifiant de collaborateur : la clé désigne une personne auprès d'un député.
            var person = new PersonMention($"{employer.Key}:collaborateur:{key}", place, excerpt, $"{given} {family}", given, family)
                { Civility = Text(staff, "qualite") };
            yield return person;
            yield return new Claim($"{mandateId}:collaborateur:{key}", place, excerpt, "collaboration parlementaire")
            {
                Person = person, Org = assembly, OtherPerson = employer, Title = "Collaborateur parlementaire",
                Starts = SourceDate.Parse(Text(staff, "dateDebut")), Ends = SourceDate.Parse(Text(staff, "dateFin")),
                Attributes = Attributes(("législature", Text(mandate, "legislature")))
            };
        }
    }

    private static string? Refused(string? type) => type switch
    {
        "PARPOL" => "rattachement à un parti, non repris",
        "GA" or "GE" or "GEVI" => "groupe d'amitié ou d'études, non repris",
        "GOUVERNEMENT" => "appartenance au gouvernement, déjà donnée par le ministère",
        "COMSENAT" or "COMSPSENAT" or "DELEGSENAT" or "GROUPESENAT" => "organe du Sénat, lu dans les données du Sénat",
        null => "mandat sans type d'organe",
        _ => null
    };

    internal static JsonElement? Child(JsonElement element, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
                return null;
        return element;
    }

    // La source écrit un élément seul sans tableau.
    internal static IEnumerable<(JsonElement Item, string Locator)> Each(JsonElement? element, string locator) => element switch
    {
        { ValueKind: JsonValueKind.Array } many => many.EnumerateArray().Select((item, i) => (item, $"{locator}/{i}")),
        { ValueKind: JsonValueKind.Object or JsonValueKind.String } one => [(one, locator)],
        _ => []
    };
}
