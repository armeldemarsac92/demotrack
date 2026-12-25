using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les scrutins publics du Sénat depuis octobre 2006, dans la base des dossiers législatifs.
// Comme à l'Assemblée, un votant est une mention sans nom, reliée par son matricule.
internal sealed class ScrutinsSenat : Source
{
    private static readonly HashSet<string> Tables = ["scr", "posvot", "stavot", "votsen"];

    internal override string Name => "senat-scrutins";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("dosleg", "https://data.senat.fr/data/dosleg/dosleg.zip")]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var (positions, statuses) = (new Dictionary<string, string>(), new Dictionary<string, string>());
        var ballots = new Dictionary<string, Activity>(StringComparer.Ordinal);
        var voters = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        // Les scrutins et les libellés précèdent les votes dans le fichier.
        foreach (var row in Senat.Lines(content, Tables))
        {
            var id = $"senat-{row["sesann"]}-{row["scrnum"]}";
            switch (row.Table)
            {
                case "posvot":
                    positions.Add(row["posvotcod"]!, row["posvotlib"]!);
                    break;
                case "stavot":
                    statuses.Add(row["stavotidt"]!, row["stavotlib"]!);
                    break;
                case "scr" when row["scrint"] is not { } title:
                    yield return new Rejection(id, row.Locator, "scrutin sans titre");
                    break;
                case "scr":
                    var day = (row["scrdateff"] ?? row["scrdat"])?.Split(' ')[0];
                    var ballot = new Activity(id, row.Locator, $"Scrutin n° {row["scrnum"]} du {day} : {row["scrint"]}", ScrutinsAssemblee.Kind, row["scrint"]!)
                    {
                        Starts = SourceDate.Parse(day),
                        // Les abstentions publiées sont les votants moins les suffrages exprimés. Les non-votants ne sont pas comptés.
                        Details = Attributes(("numéro", row["scrnum"]), ("session", row["sesann"]), ("page", $"https://www.senat.fr/scrutin-public/{row["sesann"]}/scr{row["sesann"]}-{row["scrnum"]}.html"),
                            ("type", "scrutin public"), ("publication", ScrutinsAssemblee.EveryName), ("pour", row["scrpou"]), ("contre", row["scrcon"]),
                            ("abstention", int.TryParse(row["scrvot"], out var all) && int.TryParse(row["scrsuf"], out var cast) ? $"{all - cast}" : null))
                    };
                    ballots.Add(id, ballot);
                    yield return ballot;
                    break;
                case "votsen" when !ballots.ContainsKey(id):
                    yield return new Rejection(id, row.Locator, "vote d'un scrutin absent du fichier");
                    break;
                case "votsen" when row["senmat"] is { } senator && positions.TryGetValue(row["posvotcod"] ?? "", out var position):
                    if (!voters.TryGetValue(senator, out var voter))
                    {
                        voters.Add(senator, voter = new(senator, row.Locator, senator, "", "", "") { Identifiers = [new("senat", senator)] });
                        yield return voter;
                    }
                    var notes = new[] { row["stavotidt"] is { } status && status != "0" ? statuses.GetValueOrDefault(status)?.ToLowerInvariant() : null, row["senmatdel"] is null ? null : "par délégation" };
                    var value = string.Join(", ", notes.Prepend(position).OfType<string>());
                    yield return new Participation($"{id}:{senator}", row.Locator, $"{senator} : {value}", ballots[id], ScrutinsAssemblee.Voter) { Person = voter, Value = value };
                    break;
                default:
                    yield return new Rejection(id, row.Locator, "vote sans sénateur ou sans position");
                    break;
            }
        }
    }
}
