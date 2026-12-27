using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Microsoft.VisualBasic.FileIO;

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

    internal const string Declarations = "hatvp";
    internal override string Name => Declarations;
    internal override string License => "Licence ouverte · Haute Autorité pour la transparence de la vie publique";
    internal override bool Sendable => true;
    internal override bool Employers => true;
    internal override int ReaderVersion => 6;

    private const string Site = "https://www.hatvp.fr/livraison/";
    private const string Nominative = "https://www.hatvp.fr/pages_nominatives/";

    // Toutes les déclarations, l'index, puis le fichier individuel de chaque déclaration d'intérêts :
    // lui seul relie la page nominative au numéro de la déclaration.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        await using var index = await client.GetStreamAsync(Site + "opendata/liste.csv", token);
        return [new("declarations.xml", Site + "merge/declarations.xml"), new("liste.csv", Site + "opendata/liste.csv"),
            .. ReadIndex(index).Where(line => line.Type is "di" or "dim" or "dia" or "diam" && line.File.EndsWith(".xml", StringComparison.Ordinal))
                .Select(line => new RemoteFile($"{line.Page}/{line.File}", $"{Site}dossiers/{Uri.EscapeDataString(line.File)}", Archived: true)).Distinct()];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition) => edition.ExternalId switch
    {
        "declarations.xml" => ReadDeclarations(content),
        "liste.csv" => ReadIndex(content).Where(line => line.Parliament is not null).DistinctBy(line => (line.Page, line.Parliament))
            .Select(line => line.Mention($"page:{line.Page}", $"ligne {line.Number}")),
        _ => [ReadLink(XElement.Load(content), edition.ExternalId.Split('/')[0])]
    };

    private sealed record IndexLine(int Number, string Civility, string Given, string Family, string Quality, string Type, string File,
        string Page, Identifier? Parliament)
    {
        internal PersonMention Mention(string key, string locator) =>
            new(key, locator, $"{Civility} {Given} {Family}, {Quality}. Page {Page}, identifiant {Parliament!.Value}.", $"{Given} {Family}", Given, Family)
            {
                Civility = Civility, Identifiers = [new("hatvp:page", Page), Parliament], Attributes = Attributes(("page", Nominative + Page))
            };
    }

    // L'index ne donne d'identifiant d'origine qu'aux députés et aux sénateurs.
    private static IEnumerable<IndexLine> ReadIndex(Stream content)
    {
        using var csv = new TextFieldParser(content, Encoding.UTF8) { Delimiters = [";"], HasFieldsEnclosedInQuotes = true };
        var columns = (csv.ReadFields() ?? []).Select((name, i) => (Name: name.TrimStart('\ufeff'), i)).ToDictionary(c => c.Name, c => c.i);
        for (var number = 2; csv.ReadFields() is { } fields; number++)
        {
            string Field(string name) => fields[columns[name]].Trim();
            var page = Field("url_dossier").Replace("/pages_nominatives/", "", StringComparison.Ordinal);
            if (page.Length > 0)
                yield return new(number, Field("civilite"), Field("prenom"), Field("nom"), Field("qualite"), Field("type_document"), Field("open_data"), page,
                    (Field("type_mandat"), Field("id_origine")) switch
                    {
                        (_, "") => null,
                        ("depute", var origin) => new("assemblee", "PA" + origin),
                        ("senateur", var origin) => new("senat", origin),
                        _ => null
                    });
        }
    }

    // Même clé que la déclaration du fichier complet : c'est la même pièce, qui gagne sa page nominative.
    private static Row ReadLink(XElement declaration, string page) =>
        Text(declaration, "uuid") is { } uuid && Label(declaration, "general/declarant/prenom") is { } given
            && Label(declaration, "general/declarant/nom") is { } family
            ? new PersonMention(uuid, "/declaration/general/declarant", $"{given} {family}, page {page}, déclaration {uuid}", $"{given} {family}", given, family)
            {
                Civility = Label(declaration, "general/declarant/civilite"), Identifiers = [new("hatvp:page", page)], Attributes = Attributes(("page", Nominative + page))
            }
            : new Rejection(page, page, "fichier individuel sans déclarant ou sans numéro");

    private static IEnumerable<Row> ReadDeclarations(Stream content)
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
        var territory = Territory(declaration);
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
                    var organization = new OrgMention(key, place, name, name) { Attributes = TownHall().IsMatch(name) ? territory : Attributes() };
                    yield return organization;
                    yield return Fact(key, place, kind, person, organization, titleTag is null ? null : Label(item, titleTag),
                        Text(item, "dateDebut"), Text(item, "dateFin"), filed);
                }
            }

        foreach (var (item, key, place) in Items(declaration, "mandatElectifDto", uuid, locator))
            if (Label(item, "descriptionMandat") is { } mandate)
            {
                // « Adjointe au maire de Rennes » : le mandat s'exerce à la commune de Rennes.
                var town = TownOf(mandate) is { } named ? new OrgMention(key, place, mandate, $"Commune {named}") { Attributes = territory } : null;
                if (town is not null)
                    yield return town;
                yield return Fact(key, place, "mandat électif", person, town, mandate, Text(item, "dateDebut"), Text(item, "dateFin"), filed);
            }
            else
                yield return new Rejection(key, place, "mandat sans intitulé");
    }

    internal static string? TownOf(string mandate) => Town().Match(mandate) is { Success: true } match ? match.Groups["town"].Value.Trim() : null;

    // Le département ou la région où le déclarant exerce. « 76 » est la Seine-Maritime dans une liste et l'Occitanie dans l'autre.
    private static IReadOnlyDictionary<string, string> Territory(XElement declaration) =>
        (Text(declaration, "general/organe/codeListeOrgane"), Text(declaration, "general/organe/codeOrgane")) switch
        {
            ("DEP" or "ZEP", { } code) => Attributes(("departement", code)),
            ("REG", { } code) => Attributes(("region", code)),
            ("COMM", { Length: 5 } code) when code != "00000" => Attributes(("departement", Communes.Department(code))),
            _ => Attributes()
        };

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
        string? starts, string? ends, string? filed)
    {
        // Quelques déclarants ont mis leur date de naissance à la place du début de mandat : elle n'est jamais reprise.
        var (birth, begins) = (SourceDate.Parse(person.Birth)?.Value, SourceDate.Parse(starts));
        if (birth is not null && begins is { Precision: "day" } && begins.Value == birth)
            (starts, begins) = (null, null);
        // D'autres se sont trompés d'année. Personne n'exerce avant 14 ans : la date devient inconnue, l'extrait garde ce qui est écrit.
        if (begins?.Value < birth?.AddYears(14))
            begins = new(begins!.Raw, null, null);
        return new(key, locator, string.Concat([$"{person.RawName}. {kind} : ", string.Join(", ", new[] { title, organization?.Excerpt == title ? null : organization?.Label }.OfType<string>()),
            starts is null ? "" : $", depuis {starts}", ends is null ? "" : $", jusqu'à {ends}"]), kind)
        {
            Person = person, Org = organization, Title = title, Starts = begins, Ends = SourceDate.Parse(ends),
            Attributes = Attributes(("déclaré_le", filed))
        };
    }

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

    [GeneratedRegex(@"\A(?:la )?(?:mairie|commune|ville|municipalité)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TownHall();

    // La commune nommée juste après le mandat, jusqu'à la première ponctuation.
    [GeneratedRegex(@"\b(?:maire(?: adjointe?| déléguée?)?|municipale?(?: déléguée?)?)\s+(?:-\s*)?(?:de la (?:commune|ville) |de (?=mairie )|ville )?(?:(?:commune|mairie|ville)\s+)?"
        + @"(?<town>(?:de |du |des |d['’]\s?)(?!oppos|une |la commune|commune|arrondissement|la majorité|l['’]opposition|la minorité|délégué|quartier|secteur|droite|gauche)[\p{L}][\p{L}\s'’-]*?)(?=\s*(?:\z|[,;:.(/&+\d]|\s-\s|\s(?:et|puis|depuis|jusqu|chargée?|déléguée?|en charge)\b))", RegexOptions.IgnoreCase)]
    private static partial Regex Town();

    [GeneratedRegex(@"\b(?:\+33\s*|0)\d(?:[\s.\-]*\d{2}){4}\b")]
    private static partial Regex Phone();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
