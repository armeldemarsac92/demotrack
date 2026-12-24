using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Déclarations d'intérêts publiées par la HATVP. Les déclarations de patrimoine, les rubriques sur les proches,
// les montants et les commentaires libres ne sont pas lus.
internal sealed partial class Hatvp : Source
{
    private const string Hidden = "[Données non publiées]";

    // Rubrique, nature du fait, balise de l'organisme, balise de la fonction.
    private static readonly (string Section, string Kind, string Organization, string? Title)[] Sections =
    [
        ("activProfCinqDerniereDto", "activité professionnelle", "employeur", "description"),
        ("activConsultantDto", "conseil", "nomEmployeur", "description"),
        ("participationDirigeantDto", "direction", "nomSociete", "activite"),
        ("participationFinanciereDto", "participation financière", "nomSociete", null)
    ];

    internal override string Name => "hatvp";
    internal override string License => "Licence ouverte · Haute Autorité pour la transparence de la vie publique";
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("declarations.xml", "https://www.hatvp.fr/livraison/merge/declarations.xml")]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var xml = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true });
        xml.MoveToContent();
        if (xml.LocalName != "declarations")
            throw new InvalidDataException("La racine du fichier de la HATVP a changé.");
        xml.Read();
        for (var number = 1; xml.NodeType == XmlNodeType.Element; number++)
            foreach (var row in ReadDeclaration((XElement)XNode.ReadFrom(xml), $"/declarations/declaration[{number}]"))
                yield return row;
    }

    private static IEnumerable<Row> ReadDeclaration(XElement declaration, string locator)
    {
        var type = Text(declaration, "general/typeDeclaration/id");
        if (type is not ("DI" or "DIA"))
        {
            yield return new Rejection(locator, locator, type is "DSP" or "DSPFM" ? "déclaration de patrimoine, hors périmètre" : "type de déclaration inconnu");
            yield break;
        }
        var (uuid, given, family) = (Text(declaration, "uuid"), Label(declaration, "general/declarant/prenom"), Label(declaration, "general/declarant/nom"));
        if (uuid is null || given is null || family is null)
        {
            yield return new Rejection(locator, locator, "déclarant ou identifiant absent");
            yield break;
        }

        var filed = SourceDate.Parse(Text(declaration, "dateDepot"))?.Value?.ToString("yyyy-MM-dd");
        var quality = Label(declaration, "general/qualiteDeclarantForPDF");
        var signature = $"{given} {family}{(quality is null ? "" : $", {quality}")}. Déclaration déposée le {filed ?? "(date absente)"}.";
        var person = new PersonMention(uuid, $"{locator}/general", signature, $"{given} {family}", given, family)
        {
            Civility = Label(declaration, "general/declarant/civilite"),
            Birth = Text(declaration, "general/declarant/dateNaissance"),
            Attributes = Attributes(("qualité", quality), ("déposée_le", filed), ("type", type))
        };
        yield return person;

        var organ = ReadOrgan(declaration, uuid, $"{locator}/general/organe");
        if (organ is not null)
            yield return organ;
        var role = Label(declaration, "general/qualiteMandat/labelTypeMandat") ?? Label(declaration, "general/mandat/label");
        var detail = Label(declaration, "general/qualiteDeclarant");
        yield return Fact($"{uuid}:mandat", $"{locator}/general", "mandat", person, organ,
            role is null or "Autre" ? detail ?? quality : detail is null ? role : $"{role} · {detail}",
            Text(declaration, "general/dateDebutMandat"), Text(declaration, "general/dateFinMandat"), filed);

        foreach (var (section, kind, organizationTag, titleTag) in Sections)
            foreach (var (item, key, place) in Items(declaration, section, uuid, locator))
            {
                var label = Text(item, organizationTag);
                if (label?.Contains(Hidden, StringComparison.Ordinal) == true)
                    yield return new Rejection(key, place, "nom d'organisme non publié par la HATVP");
                else if (Label(item, organizationTag) is not { } name)
                    yield return new Rejection(key, place, "ligne sans organisme nommé");
                else
                {
                    var organization = new OrgMention(key, place, name, name);
                    yield return organization;
                    yield return Fact(key, place, kind, person, organization, titleTag is null ? null : Label(item, titleTag),
                        Text(item, "dateDebut"), Text(item, "dateFin"), filed);
                }
            }

        foreach (var (item, key, place) in Items(declaration, "mandatElectifDto", uuid, locator))
            if (Label(item, "descriptionMandat") is { } mandate)
                yield return Fact(key, place, "mandat électif", person, null, mandate, Text(item, "dateDebut"), Text(item, "dateFin"), filed);
            else
                yield return new Rejection(key, place, "mandat sans intitulé");
    }

    // L'organe du mandat principal. Pour un parlementaire, la source donne la circonscription : l'organe est son assemblée.
    private static OrgMention? ReadOrgan(XElement declaration, string uuid, string locator)
    {
        var name = Label(declaration, "general/organe/labelOrgane");
        var label = (Label(declaration, "general/qualiteMandat/labelTypeMandat"), Label(declaration, "general/mandat/label")) switch
        {
            ("Député", _) => "Assemblée nationale",
            ("Sénateur", _) => "Sénat",
            (_, "Député européen") => "Parlement européen",
            _ => Label(declaration, "general/qualiteMandat/labelOrgane") is ("Département" or "Région" or "Commune") and var caption && name is not null
                ? $"{caption} {name}" : name
        };
        var list = Text(declaration, "general/organe/codeListeOrgane");
        return label is null ? null : new OrgMention($"{uuid}:organe", locator, name ?? label, label)
        {
            Identifiers = list is "DEP" or "REG" or "COMM" && Text(declaration, "general/organe/codeOrgane") is { } code && code != "00000"
                ? [new($"insee:{list}", code)] : []
        };
    }

    private static Claim Fact(string key, string locator, string kind, PersonMention person, OrgMention? organization, string? title,
        string? starts, string? ends, string? filed) =>
        new(key, locator, string.Concat([$"{person.RawName}. {kind} : ", string.Join(", ", new[] { title, organization?.Label }.OfType<string>()),
            starts is null ? "" : $", depuis {starts}", ends is null ? "" : $", jusqu'à {ends}"]), kind)
        {
            Person = person, Org = organization, Title = title, Starts = SourceDate.Parse(starts), Ends = SourceDate.Parse(ends),
            Attributes = Attributes(("déclaré_le", filed))
        };

    private static IEnumerable<(XElement Item, string Key, string Locator)> Items(XElement declaration, string section, string uuid, string locator) =>
        declaration.Elements(section).Elements("items").Elements("items").Select((item, i) =>
            (item, $"{uuid}:{section}:{i + 1}", $"{locator}/{section}/items/items[{i + 1}]"));

    private static string? Text(XElement element, string path) =>
        path.Split('/').Aggregate((XElement?)element, (current, name) => current?.Element(name))?.Value.Trim() is { Length: > 0 } text ? text : null;

    // Un libellé publiable : ni mention vide, ni donnée masquée, ni coordonnée privée.
    private static string? Label(XElement element, string path) =>
        Text(element, path) is { Length: > 1 } text && text.Any(char.IsLetter) && !text.Contains(Hidden, StringComparison.Ordinal)
        && !text.Contains('@') && !Empty().IsMatch(text) && !Phone().IsMatch(text) ? Spaces().Replace(text, " ") : null;

    [GeneratedRegex(@"\A(?:n[ée]ant|non|non renseignée?s?|non applicable|sans objet|n/?a|r\.?\s*a\.?\s*s|rien à signaler|aucune?)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Empty();

    [GeneratedRegex(@"\b(?:\+33\s*|0)\d(?:[\s.\-]*\d{2}){4}\b")]
    private static partial Regex Phone();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
