using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les scrutins publics du Sénat depuis octobre 2006, dans la base des dossiers législatifs.
// Comme à l'Assemblée, un votant est une mention sans nom, reliée par son matricule.
internal sealed partial class ScrutinsSenat : Source
{
    private static readonly HashSet<string> Tables = ["loi", "typloi", "scr", "posvot", "stavot", "votsen"];
    // Un titre plus court, « pour 2007 », est celui de plusieurs lois : il lui faut son intitulé complet.
    private const int ShortestTitle = 4;

    internal override string Name => "senat-scrutins";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override int ReaderVersion => 2;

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
        var laws = new List<Law>();
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var waiting = new List<Senat.Line>();
        // Les lois, les scrutins et les libellés précèdent les votes dans le fichier.
        foreach (var row in Senat.Lines(content, Tables))
        {
            // Le type des lois suit les scrutins : ils attendent le premier vote.
            if (row.Table == "votsen" && waiting.Count > 0)
            {
                var titled = laws.Select(l => l with { Full = types.GetValueOrDefault(l.Type) is { } type ? $" {type} {l.Title} " : null }).ToArray();
                foreach (var ballot in waiting.Select(w => ReadBallot(w, titled)))
                {
                    ballots.Add(ballot.Key, ballot);
                    yield return ballot;
                }
                waiting.Clear();
            }
            var id = $"senat-{row["sesann"]}-{row["scrnum"]}";
            switch (row.Table)
            {
                case "loi":
                    if (row["signet"] is { } folder && Session().Match(folder) is { Success: true } session && Names.Label(row["loitit"] ?? "") is { Length: > 0 } name)
                        laws.Add(new(int.Parse(session.Groups["year"].Value) % 100 + 2000, row["typloicod"] ?? "", name, Names.Label(row["loient"] ?? ""), folder));
                    break;
                case "typloi":
                    types.Add(row["typloicod"]!, Names.Label(row["typloilib"] ?? ""));
                    break;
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
                    waiting.Add(row);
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
    private static Activity ReadBallot(Senat.Line row, Law[] laws)
    {
        var day = (row["scrdateff"] ?? row["scrdat"])?.Split(' ')[0];
        return new($"senat-{row["sesann"]}-{row["scrnum"]}", row.Locator, $"Scrutin n° {row["scrnum"]} du {day} : {row["scrint"]}", ScrutinsAssemblee.Kind, row["scrint"]!)
        {
            Starts = SourceDate.Parse(day),
            // Les abstentions publiées sont les votants moins les suffrages exprimés. Les non-votants ne sont pas comptés.
            Details = Attributes(("numéro", row["scrnum"]), ("session", row["sesann"]), ("page", $"https://www.senat.fr/scrutin-public/{row["sesann"]}/scr{row["sesann"]}-{row["scrnum"]}.html"),
                ("type", "scrutin public"), ("publication", ScrutinsAssemblee.EveryName), ("pour", row["scrpou"]), ("contre", row["scrcon"]), (DossiersLegislatifs.Key, Folder(laws, row["scrint"]!, row["sesann"]!)),
                ("abstention", int.TryParse(row["scrvot"], out var all) && int.TryParse(row["scrsuf"], out var cast) ? $"{all - cast}" : null))
        };
    }

    // Folder : « pjl25-285 » pour la session 2025-2026, ou « pjlf2027 ». Full : le type et le titre, « projet de loi de finances pour 2027 ».
    private sealed record Law(int Year, string Type, string Title, string Heading, string Folder)
    {
        internal string? Full { get; init; }

        // Le plus long intitulé de cette loi que cite le texte, ou zéro.
        internal int CitedIn(string text) => Full is not null && text.Contains(Full, StringComparison.Ordinal) ? Full.Length + Longer
            : Title.Split(' ').Length >= ShortestTitle && text.Contains($" {Title} ", StringComparison.Ordinal) ? Title.Length
            // « Financement de la sécurité sociale pour 2027 » contient déjà le titre, « pour 2027 ».
            : Heading.Split(' ').Length >= ShortestTitle && Heading.EndsWith($" {Title}", StringComparison.Ordinal) && text.Contains($" {Heading} ", StringComparison.Ordinal) ? Heading.Length : 0;

        // L'intitulé complet passe toujours avant le titre seul.
        private const int Longer = 10_000;
    }

    // Le Sénat ne dit pas à quel dossier appartient un scrutin, mais l'intitulé cite la loi.
    // Le lien n'est fait que si un seul dossier porte le plus long intitulé cité.
    private static string? Folder(Law[] laws, string subject, string session)
    {
        var (text, year) = ($" {Names.Label(subject)} ", int.Parse(session));
        var cited = laws.Where(l => l.Year <= year + 1 && l.Year >= year - Oldest).Select(l => (l.Folder, Length: l.CitedIn(text))).Where(l => l.Length > 0).ToArray();
        var longest = cited.Where(l => l.Length == cited.Max(c => c.Length)).Select(l => l.Folder).Distinct().ToArray();
        return longest.Length == 1 ? longest[0] : null;
    }

    // Un texte se vote dans les années qui suivent son dépôt.
    private const int Oldest = 8;

    [GeneratedRegex(@"^[a-z]+(?:(?<year>[0-4]\d)-|(?<year>20\d\d)$)")]
    private static partial Regex Session();
}
