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

    // Les noms de colonnes d'avant le 4 janvier 2027, et leur équivalent. Les fichiers déjà gardés les portent encore.
    private static readonly Dictionary<string, string> Former = new()
    {
        ["auid"] = "id_amendement",
        ["number"] = "numero_amendement",
        ["text_ref"] = "id_texte_legislatif",
        ["author_type"] = "type_auteur",
        ["article_designation"] = "designation_article",
        ["signer_auid"] = "id_depute_premier_signataire",
        ["filing_date"] = "date_depot",
        ["fate"] = "sort_amendement",
        ["state_label"] = "libelle_etat",
        ["parent_auid"] = "id_amendement_parent",
        ["sort_date"] = "date_sort",
        ["legislature_number"] = "legislature",
        ["examining_body"] = "organe_examen",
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
        var columns = (csv.ReadFields() ?? []).Select((name, i) => (Name: name.TrimStart('\ufeff'), i)).Select(c => (Name: Former.GetValueOrDefault(c.Name, c.Name), c.i)).ToDictionary(c => c.Name, c => c.i);
        var authors = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        for (var line = 2; csv.ReadFields() is { } fields; line++)
        {
            string? Cell(string name) => fields[columns[name]].Trim() is { Length: > 0 } value ? value : null;
            var locator = $"ligne {line}";
            if (Cell("id_amendement") is not { } id || Cell("numero_amendement") is not { } number || Cell("id_texte_legislatif") is not { } bill || Cell("type_auteur") is not { } signer)
            {
                yield return new Rejection(locator, locator, "amendement sans numéro, sans texte ou sans auteur");
                continue;
            }
            var place = Cell("designation_article");
            var actor = signer == "Gouvernement" ? null : Cell("id_depute_premier_signataire");
            var activity = new Activity(id, locator, $"Amendement n° {number}{(place is null ? "" : $", {place}")}", AmendementsAssemblee.Kind, $"Amendement n° {number}")
            {
                Starts = SourceDate.Parse(Cell("date_depot")), Status = Cell("sort_amendement") ?? Cell("libelle_etat"),
                Details = Attributes((AmendementsAssemblee.BillKey, bill), (AmendementsAssemblee.ParentKey, Cell("id_amendement_parent")), (AmendementsAssemblee.Decided, Cell("date_sort")), ("article", place), ("déposé_par", signer),
                    (AmendementsAssemblee.Signed, actor), ("page", Page(Cell("legislature"), bill, Cell("organe_examen"), number)))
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

    private static string? Page(string? term, string bill, string? committee, string number)
    {
        // Les commissions n'ont pas de page pour la seconde partie des budgets de la XIVe législature.
        if (committee is null || term == "14" && committee != "AN" && number.StartsWith("II-", StringComparison.Ordinal))
            return null;
        var scope = committee.StartsWith("PO", StringComparison.Ordinal) ? Committees.GetValueOrDefault(committee) : committee;
        return scope is null || AmendementsAssemblee.Address(bill, scope, number) is not { } address ? null : term == "14" ? $"{Site}14/{address}.asp" : $"{Site}dyn/{term}/{address}";
    }
}
