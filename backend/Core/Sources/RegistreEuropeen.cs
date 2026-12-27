using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le registre de transparence de l'Union européenne : les organismes français inscrits, leurs moyens, leurs clients et leurs personnes accréditées.
// L'adresse et le téléphone ne sont pas repris : un indépendant y donne parfois son domicile. Du siège, seul le département est gardé.
internal class RegistreEuropeen : Source
{
    internal const string Id = "registre-europeen";
    internal const string Kind = "inscription au registre européen";
    internal const string Registrant = "inscrit";
    internal const string Client = "client à Bruxelles";

    internal override string Name => Id;
    internal override string License => "CC BY 4.0 · Commission européenne";
    // Le fichier est refait chaque jour, une inscription change une fois par an.
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 3;

    // L'édition du jour, et celles de janvier et de juin : un organisme sorti du registre n'est plus que dans celles-là.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        await using var catalogue = await client.GetStreamAsync(new Uri("https://data.europa.eu/api/hub/search/datasets/transparency-register"), token);
        using var json = await JsonDocument.ParseAsync(catalogue, cancellationToken: token);
        var editions = Items(json.RootElement.GetProperty("result"), "distributions").Select(d => d.Item)
            .Where(d => d.TryGetProperty("format", out var format) && Text(format, "id") == "XML" && d.TryGetProperty("title", out var title) && Past(Text(title, "en")))
            .Select(d => new RemoteFile("organismes", d.GetProperty("access_url")[0].GetString()!, Archived: true)).ToArray();
        return editions.Length > 0 ? [.. editions, new("organismes", "https://transparency-register.europa.eu/odplastorganisationxml_en")]
            : throw new InvalidDataException("Les éditions passées du registre européen ont changé de nom.");
    }

    // Avant juin 2022, le fichier avait une autre forme.
    internal static bool Past(string? title) => Regex.Match(title ?? "", @"^Organisations in Transparency Register\W+(20\d\d)\W+(JANUARY|JUNE)\W*$") is { Success: true } edition
        && string.CompareOrdinal(edition.Groups[1].Value + (edition.Groups[2].Value == "JUNE" ? "-06" : "-01"), "2022-06") >= 0;

    internal override DateOnly? PublishedOn(Stream content) =>
        Elements(content, "exportDate").FirstOrDefault() is { } day ? SourceDate.Parse(day.Value)?.Value : null;

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var french = 0;
        foreach (var item in Elements(content, "interestRepresentative"))
        {
            var office = item.Element("headOffice");
            if (!string.Equals(Text(office, "country"), "FRANCE", StringComparison.OrdinalIgnoreCase))
                continue;
            french++;
            if (Text(item, "identificationCode") is not { } code || Text(item.Element("name"), "originalName") is not { } name)
            {
                yield return new Rejection("inscrit", "inscrit", "inscrit sans numéro ou sans nom");
                continue;
            }
            var organization = Organization(code, name, Text(office, "postCode"));
            yield return organization;
            var (finances, registered) = (item.Element("financialData"), SourceDate.Parse(Text(item, "registrationDate")));
            var year = finances?.Element("closedYear");
            // Chaque inscrit déclare l'un des trois, selon ce qu'il représente.
            var (label, amount) = new[] { ("dépenses", "costs"), ("recettes", "totalAnnualRevenue"), ("budget", "totalBudget") }
                .Select(m => (m.Item1, Amount(year?.Element(m.Item2)))).FirstOrDefault(m => m.Item2 is not null);
            var activity = new Activity(code, code, $"{name}, inscrit sous le numéro {code} depuis le {registered?.Raw}." + (amount is null ? "" : $" {char.ToUpperInvariant(label[0])}{label[1..]} : {amount} euros."),
                Kind, "Inscription au registre de transparence de l'Union européenne")
            {
                // La date de l'inscription n'est pas celle de ses clients, déclarés pour un exercice récent.
                Details = Attributes(("inscrit_le", registered?.Raw), ("catégorie", Text(item, "registrationCategory")), ("représente", Text(item, "interestRepresented")),
                    ("domaines", Join(item.Descendants("interest").Select(i => Text(i, "name")))), (label ?? "", amount), ("exercice_début", Text(year, "startDate")), ("exercice_fin", Text(year, "endDate")),
                    ("effectif", Text(item.Element("members"), "members")), ("équivalent_temps_plein", Round(Text(item.Element("members"), "membersFTE"))), ("page", Page(code)))
            };
            yield return activity;
            yield return new Participation($"{code}:{Registrant}", code, name, activity, Registrant) { Org = organization };
            // Le même client revient d'un exercice à l'autre, et pour chaque texte suivi.
            foreach (var client in (finances?.Descendants("client") ?? []).Select(c => Text(c, "name")).OfType<string>().DistinctBy(OrgKey))
            {
                var mention = new OrgMention($"{code}:{OrgKey(client):N}", code, $"{name}. Client déclaré : {client}", client);
                yield return mention;
                yield return new Participation($"{code}:{OrgKey(client):N}", code, mention.Excerpt, activity, Client) { Org = mention };
            }
        }
        if (french == 0)
            throw new InvalidDataException("Le registre européen a changé de forme : aucun inscrit français.");
    }

    internal static OrgMention Organization(string code, string name, string? post) => new($"{code}:{OrgKey(name):N}", code, $"{name}, registre de transparence n° {code}", name)
    {
        Identifiers = [new(Organizations.Registration, code)],
        Attributes = Attributes((Organizations.Seat, Department(post)))
    };

    // Un code postal corse ne dit pas son département par ses deux premiers chiffres. « 00000 » n'en a aucun.
    private static string? Department(string? post) => post?.Replace(" ", "") is not { Length: 5 } code || !code.All(char.IsAsciiDigit) ? null : code[..2] switch
    {
        "20" => code[2] is '0' or '1' ? "2A" : "2B",
        "00" or "96" or "98" or "99" => null,
        _ => Communes.Department(code)
    };

    internal static string Page(string code) => $"https://transparency-register.europa.eu/search-register-or-update/organisation-detail_en?id={code}";
    private static Guid OrgKey(string name) => Ids.From(Names.Label(name));
    private static string? Join(IEnumerable<string?> values) => string.Join(Lobbying.Separator, values.OfType<string>().Distinct().Order(StringComparer.Ordinal));
    private static string? Round(string? number) => decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? decimal.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture) : null;

    // Une tranche, « 25000-49999 », « -10000 » ou « 10000000- », ou un montant.
    private static string? Amount(XElement? declared) => declared?.Element("range") is { } range && (Text(range, "min") ?? Text(range, "max")) is not null
        ? $"{Text(range, "min")}-{Text(range, "max")}" : Text(declared, "absoluteCost");

    // Quelques caractères de contrôle traînent dans les textes.
    protected static string? Text(XElement? parent, string name) =>
        parent?.Element(name)?.Value is { } text && string.Join(' ', string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Split(' ', StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } clean ? clean : null;

    // Le fichier se dit en XML 1.1, que .NET ne lit pas : sa première ligne est passée. 120 Mo : un élément à la fois.
    protected static IEnumerable<XElement> Elements(Stream content, string name)
    {
        using var text = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
        // L'édition de juin 2024 n'a pas cette ligne : c'est la racine qui est passée, et la lecture s'arrête avant sa fin.
        if (text.ReadLine() is not { } first || !first.StartsWith("<?xml", StringComparison.Ordinal) && !first.StartsWith("<ListOfIRPublicDetail", StringComparison.Ordinal))
            throw new InvalidDataException("Le registre européen a changé de forme.");
        using var xml = XmlReader.Create(text, new() { CheckCharacters = false, IgnoreWhitespace = true, ConformanceLevel = ConformanceLevel.Fragment });
        xml.MoveToContent();
        while (!xml.EOF && !(xml.NodeType == XmlNodeType.EndElement && xml.LocalName == "resultList"))
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == name)
            {
                var item = (XElement)XNode.ReadFrom(xml);
                // Jusqu'en janvier 2024, les éléments portent l'espace de noms de la racine.
                foreach (var element in item.DescendantsAndSelf())
                    element.Name = element.Name.LocalName;
                yield return item;
            }
            else
                xml.Read();
    }
}

// Les personnes accréditées au Parlement européen par un inscrit français. L'accréditation vaut un an au plus et se renouvelle :
// sa date prouve l'activité ce jour-là, ni son début ni sa fin.
internal sealed class AccreditationsEuropeennes : RegistreEuropeen
{
    internal override string Name => "registre-europeen-personnes";
    // Les numéros des inscrits français.
    internal static readonly string Registrants = $"SELECT DISTINCT n->>'value' FROM core.org_mention, jsonb_array_elements(identifiers) n WHERE n->>'authority' = '{Organizations.Registration}' AND source = '{Id}'";
    internal override string Keeping => Registrants;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("personnes", "https://transparency-register.europa.eu/odplastaccreditedxml_en")]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Elements(content, "accreditedPerson"))
        {
            if (Text(item, "orgIdentificationCode") is not { } code || !edition.Kept.Contains(code))
                continue;
            if ((Text(item, "firstName"), Text(item, "lastName"), Text(item, "orgName")) is not ({ } given, { } family, { } name))
            {
                yield return new Rejection(code, code, "personne sans nom complet");
                continue;
            }
            var organization = Organization(code, name, null);
            if (organizations.Add(organization.Key))
                yield return organization;
            var (key, from) = ($"{code}:{Ids.From(given, family):N}", SourceDate.Parse(Text(item, "accreditationStartDate")));
            var excerpt = $"{name}. Personne accréditée au Parlement européen : {given} {family}, du {from?.Raw} au {Text(item, "accreditationEndDate")}";
            var person = new PersonMention(key, code, excerpt, $"{given} {family}", given, family);
            yield return person;
            yield return new Claim(key, code, excerpt, Lobbying.Representative)
            {
                Person = person, Org = organization, Title = "Représentant d’intérêts accrédité au Parlement européen",
                Attributes = Attributes(("déclaré_le", from?.Value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("page", Page(code)))
            };
        }
    }
}
