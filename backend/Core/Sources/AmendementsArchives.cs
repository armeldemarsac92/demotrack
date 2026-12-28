using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Microsoft.VisualBasic.FileIO;

namespace Demotrack.Core.Sources;

// Les amendements déposés à l'Assemblée de juillet 2012 à juin 2024. Le serveur de l'Assemblée coupe ses propres archives avant la fin : Eutyn les republie en tableaux.
// Seul l'auteur y garde son identifiant officiel. Les cosignataires n'ont qu'un nom de famille : ils ne sont reliés à personne.
internal sealed partial class AmendementsArchives : Source
{
    private const string Site = "https://www.assemblee-nationale.fr/";

    // La XIVe législature désigne ses commissions par leur numéro. Les commissions spéciales n'y sont pas : leur adresse n'est pas connue.
    private static readonly Dictionary<string, string> Committees = new()
    {
        ["AN"] = "AN", ["PO59051"] = "CION_LOIS", ["PO419610"] = "CION-ECO", ["PO420120"] = "CION-SOC", ["PO59048"] = "CION_FIN", ["PO419865"] = "CION-DVP", ["PO419604"] = "CION-CEDU", ["PO59047"] = "CION_AFETR", ["PO59046"] = "CION_DEF"
    };

    internal override string Name => "assemblee-amendements-archives";
    internal override string License => "Licence ouverte 2.0 · Eutyn, d'après l'Assemblée nationale";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>(
        [.. from term in new[] { ("14", "_XIV"), ("15", "_XV"), ("16", "") }
            from file in new RemoteFile[]
            {
                new($"{term.Item1}-textes", $"https://data.assemblee-nationale.fr/static/openData/repository/{term.Item1}/loi/dossiers_legislatifs/Dossiers_Legislatifs{term.Item2}.json.zip", Archived: true),
                new(term.Item1, $"https://data.eutyn.fr/open-data/latest/amendements_L{term.Item1}.csv")
            }
            select file]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition) => edition.ExternalId.EndsWith("textes", StringComparison.Ordinal) ? ReadBills(content) : ReadAmendments(content);

    // Un fichier par texte, ou un seul pour toute la XIVe législature.
    private static IEnumerable<Row> ReadBills(Stream content)
    {
        using var zip = OpenZip(content);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            foreach (var (document, locator) in Assemblee.Each(Assemblee.Child(json.RootElement, "document"), entry.FullName)
                .Concat(Assemblee.Each(Assemblee.Child(json.RootElement, "export", "textesLegislatifs", "document"), $"{entry.FullName}#/export/textesLegislatifs/document")))
                foreach (var row in AmendementsAssemblee.ReadBill(document, locator))
                    yield return row;
        }
    }

    private static IEnumerable<Row> ReadAmendments(Stream content)
    {
        using var csv = new TextFieldParser(content, Encoding.UTF8) { Delimiters = [","], HasFieldsEnclosedInQuotes = true };
        var columns = (csv.ReadFields() ?? []).Select((name, i) => (Name: name.TrimStart('\ufeff'), i)).ToDictionary(c => c.Name, c => c.i);
        var authors = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        for (var line = 2; csv.ReadFields() is { } fields; line++)
        {
            string? Cell(string name) => fields[columns[name]].Trim() is { Length: > 0 } value ? value : null;
            var locator = $"ligne {line}";
            if (Cell("auid") is not { } id || Cell("number") is not { } number || Cell("text_ref") is not { } bill || Cell("author_type") is not { } signer)
            {
                yield return new Rejection(locator, locator, "amendement sans numéro, sans texte ou sans auteur");
                continue;
            }
            var place = Cell("article_designation");
            var actor = signer == "Gouvernement" ? null : Cell("signer_auid");
            var activity = new Activity(id, locator, $"Amendement n° {number}{(place is null ? "" : $", {place}")}", AmendementsAssemblee.Kind, $"Amendement n° {number}")
            {
                Starts = SourceDate.Parse(Cell("filing_date")), Status = Cell("fate") ?? Cell("state_label"),
                Details = Attributes((AmendementsAssemblee.BillKey, bill), (AmendementsAssemblee.ParentKey, Cell("parent_auid")), (AmendementsAssemblee.Decided, Cell("sort_date")), ("article", place), ("déposé_par", signer),
                    (AmendementsAssemblee.Signed, actor), ("page", Page(Cell("legislature_number"), bill, Cell("examining_body"), number)))
            };
            yield return activity;
            if (actor is null)
                continue;
            if (!authors.TryGetValue(actor, out var person))
            {
                authors.Add(actor, person = new(actor, $"{locator}, {actor}", actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
                yield return person;
            }
            yield return new Participation($"{id}:{actor}", locator, AmendementsAssemblee.Author, activity, AmendementsAssemblee.Author) { Person = person };
        }
    }

    // Un budget a deux parties, chacune sous son texte : « I-CF933 » se lit à « 1255A/CION_FIN/CF933 », « II-CL133 » à « 0273C/CION_LOIS/CL133 ».
    private static string? Page(string? term, string bill, string? committee, string number)
    {
        if (AmendementsAssemblee.Amended().Match(bill) is not { Success: true } match || committee is null || (committee.StartsWith("PO", StringComparison.Ordinal) ? Committees.GetValueOrDefault(committee) : committee) is not { } scope)
            return null;
        var (part, alone) = number.Split(' ')[0].Split('-', 2) switch { ["I", var rest] => ("A", rest), ["II", var rest] => ("C", rest), _ => ("", number.Split(' ')[0]) };
        // Les commissions n'ont pas de page pour la seconde partie des budgets de la XIVe législature.
        if (term == "14" && part == "C" && scope != "AN")
            return null;
        var path = $"{term}/amendements/{int.Parse(match.Groups["number"].Value):D4}{part}/{scope}/{alone}";
        return term == "14" ? $"{Site}{path}.asp" : $"{Site}dyn/{path}";
    }
}
