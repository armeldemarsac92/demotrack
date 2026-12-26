using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les scrutins publics de l'Assemblée depuis la XIVe législature, avec la position de chaque député nommé.
// Le fichier ne donne pas les noms : un votant est une mention sans nom, reliée par son identifiant officiel.
internal sealed class ScrutinsAssemblee : Source
{
    internal const string Kind = "scrutin";
    internal const string Voter = "votant";
    internal const string EveryName = "DecompteNominatif";
    internal const string NonVoter = "non-votant";

    // Ce que dit le décompte publié, et sous quels noms il range les votants.
    internal static readonly (string Position, string Published, string[] Lists)[] Positions =
    [
        ("pour", "pour", ["pours", "pour"]), ("contre", "contre", ["contres", "contre"]), ("abstention", "abstentions", ["abstentions", "abstention"]),
        (NonVoter, "nonVotants", ["nonVotants", "nonVotant", "nonVotantsVolontaires"])
    ];

    internal override string Name => "assemblee-scrutins";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>(
        [
            new("14", folder + "14/loi/scrutins/Scrutins_XIV.json.zip", Archived: true), new("15", folder + "15/loi/scrutins/Scrutins_XV.json.zip", Archived: true),
            new("16", folder + "16/loi/scrutins/Scrutins.json.zip", Archived: true), new("17", folder + "17/loi/scrutins/Scrutins.json.zip")
        ]);
    }

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var voters = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            // La XIVe législature tient dans un seul fichier, les suivantes ont un fichier par scrutin.
            var ballots = Assemblee.Child(json.RootElement, "scrutins", "scrutin") ?? Assemblee.Child(json.RootElement, "scrutin");
            foreach (var (ballot, _) in Assemblee.Each(ballots, ""))
                foreach (var row in ReadBallot(ballot, entry.FullName, voters))
                    yield return row;
        }
    }

    private static IEnumerable<Row> ReadBallot(JsonElement ballot, string file, Dictionary<string, PersonMention> voters)
    {
        if (Text(ballot, "uid") is not { } id || Text(ballot, "numero") is not { } number || Text(ballot, "legislature") is not { } legislature || Text(ballot, "titre") is not { } title)
        {
            yield return new Rejection(file, file, "scrutin sans numéro ou sans titre");
            yield break;
        }
        var (published, day) = (Assemblee.Child(ballot, "syntheseVote", "decompte"), Text(ballot, "dateScrutin"));
        var activity = new Activity(id, $"{file}, {id}", $"Scrutin n° {number} du {day} : {title}", Kind, title)
        {
            Starts = SourceDate.Parse(day), Status = Assemblee.Child(ballot, "sort") is { } outcome ? Text(outcome, "code") : null,
            Details = Attributes([("numéro", number), ("législature", legislature), ("page", $"https://www.assemblee-nationale.fr/dyn/{legislature}/scrutins/{number}"),
                ("type", Assemblee.Child(ballot, "typeVote") is { } type ? Text(type, "libelleTypeVote") : null), ("publication", Text(ballot, "modePublicationDesVotes")),
                (DossiersLegislatifs.Key, Assemblee.Child(ballot, "objet", "dossierLegislatif") is { } folder ? Text(folder, "dossierRef") : null),
                .. Positions.Select(p => (p.Position, published is { } count ? Text(count, p.Published) : null))])
        };
        yield return activity;

        foreach (var (group, _) in Assemblee.Each(Assemblee.Child(ballot, "ventilationVotes", "organe", "groupes", "groupe"), ""))
            foreach (var (position, _, lists) in Positions)
                foreach (var (vote, _) in lists.SelectMany(list => Assemblee.Each(Assemblee.Child(group, "vote", "decompteNominatif", list, "votant"), "")))
                {
                    if (Text(vote, "acteurRef") is not { } actor)
                    {
                        yield return new Rejection(id, file, "votant sans identifiant");
                        continue;
                    }
                    if (!voters.TryGetValue(actor, out var voter))
                    {
                        voters.Add(actor, voter = new(actor, $"{file}, {actor}", actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
                        yield return voter;
                    }
                    // La source dit pourquoi un député présent n'a pas pris part au vote. Une absence n'y est jamais écrite.
                    var note = Text(vote, "parDelegation") == "true" ? "par délégation" : position != NonVoter ? null : Text(vote, "causePositionVote") switch
                    {
                        "PAN" => "préside l'Assemblée nationale", "PSE" => "préside la séance", "MG" => "membre du Gouvernement", _ => null
                    };
                    var value = note is null ? position : $"{position}, {note}";
                    yield return new Participation($"{id}:{actor}", $"{file}, {id}, {actor}", value, activity, Voter) { Person = voter, Value = value };
                }
    }
}
