using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les questions des sénateurs au Gouvernement depuis 1978, avec les mêmes types que celles de l'Assemblée.
internal sealed class QuestionsSenat : Source
{
    private static readonly HashSet<string> Tables = ["sortquestion", "tam_questions"];
    private static readonly Dictionary<string, string> Types = new()
    {
        ["QE"] = "question écrite", ["QG"] = "question au Gouvernement", ["QOSD"] = "question orale sans débat", ["QOAD"] = "question orale avec débat", ["QOAE"] = "question orale européenne", ["QC"] = "question crible"
    };
    // « En cours », ou « réponse reçue » mais pas encore publiée.
    private static readonly string[] Open = ["0", "10"];

    internal override string Name => "senat-questions";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("questions", "https://data.senat.fr/data/questions/questions.zip")]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var outcomes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var askers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Les libellés du sort précèdent les questions dans le fichier.
        foreach (var row in Senat.Lines(content, Tables))
            if (row.Table == "sortquestion")
                outcomes.Add(row["sorquecod"]!, row["sorquelib"]);
            else if (row.Table == "tam_questions")
            {
                if (row["reference"] is not { } reference || row["matricule"] is not { } senator || row["titre"] is not { } title || row["datejodepot"]?.Split(' ')[0] is not { } asked
                    || !Types.TryGetValue(row["natquecod"] ?? "", out var type) || !seen.Add(reference))
                {
                    yield return new Rejection(row["reference"] ?? row.Locator, row.Locator, "question sans référence, sans titre ou sans auteur, ou déjà lue");
                    continue;
                }
                var answer = row["datejorep1"]?.Split(' ')[0];
                var activity = new Activity($"senat-{reference}", row.Locator, $"{char.ToUpperInvariant(type[0])}{type[1..]} n° {row["numero"]} du {asked} : {title}", QuestionsAssemblee.Kind, title)
                {
                    Starts = SourceDate.Parse(asked), Ends = SourceDate.Parse(answer ?? (Open.Contains(row["sorquecod"]) ? null : row["datecloture"]?.Split(' ')[0])),
                    Status = answer is not null ? QuestionsAssemblee.Answered : Open.Contains(row["sorquecod"]) ? QuestionsAssemblee.Waiting : outcomes.GetValueOrDefault(row["sorquecod"] ?? ""),
                    Details = Attributes(("numéro", row["numero"]), ("type", type), ("thème", row["rubrique"]), ("ministre", row["mindepotlib"]),
                        ("page", $"https://www.senat.fr/questions/base/{asked[..4]}/q{reference}.html"))
                };
                yield return activity;
                if (!askers.TryGetValue(senator, out var person))
                {
                    askers.Add(senator, person = new(senator, row.Locator, senator, "", "", "") { Identifiers = [new("senat", senator)] });
                    yield return person;
                }
                yield return new Participation($"{activity.Key}:{senator}", row.Locator, QuestionsAssemblee.Asker, activity, QuestionsAssemblee.Asker) { Person = person };
            }
    }
}
