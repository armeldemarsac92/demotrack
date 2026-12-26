using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les questions des députés au Gouvernement depuis la XVe législature : écrites, orales sans débat, et au Gouvernement.
// Le fichier ne donne pas le nom de l'auteur : c'est une mention sans nom, reliée par son identifiant officiel.
internal sealed class QuestionsAssemblee : Source
{
    internal const string Kind = "question";
    // Un amendement a déjà un « auteur » : les deux listes restent distinctes.
    internal const string Asker = "auteur de la question";
    internal const string Answered = "Avec réponse";
    internal const string Waiting = "Sans réponse";

    private static readonly Dictionary<string, string> Types = new() { ["QE"] = "question écrite", ["QG"] = "question au Gouvernement", ["QOSD"] = "question orale sans débat" };

    internal override string Name => "assemblee-questions";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>([.. from term in new[] { ("15", "_XV"), ("16", ""), ("17", "") }
            from kind in new[] { "Questions_ecrites", "Questions_gouvernement", "Questions_orales_sans_debat" }
            select new RemoteFile($"{term.Item1}-{kind}", $"{folder}{term.Item1}/questions/{kind.ToLowerInvariant()}/{kind}{term.Item2}.json.zip", Archived: term.Item1 != "17")]);
    }

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var askers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            if (Assemblee.Child(json.RootElement, "question") is { } question)
                foreach (var row in ReadQuestion(question, entry.FullName, askers))
                    yield return row;
        }
    }

    private static IEnumerable<Row> ReadQuestion(JsonElement question, string file, Dictionary<string, PersonMention> askers)
    {
        var (named, topic) = (Assemblee.Child(question, "identifiant") ?? default, Assemblee.Child(question, "indexationAN") ?? default);
        // Une question peut avoir plusieurs analyses : elles se lisent à la suite. La XVe législature écrit « ANALYSE » et « ANA ».
        var title = string.Join(", ", Assemblee.Each(Assemblee.Child(topic, "analyses", "analyse") ?? Assemblee.Child(topic, "ANALYSE", "ANA"), "").Select(a => a.Item.ToString().Trim())) is { Length: > 0 } analysis ? analysis : Text(topic, "rubrique");
        if (Text(question, "uid") is not { } id || Text(named, "numero") is not { } number || Text(named, "legislature") is not { } term || title is null
            || !Types.TryGetValue(Text(question, "type") ?? "", out var type) || Assemblee.Child(question, "auteur", "identite") is not { } author || Text(author, "acteurRef") is not { } actor)
        {
            yield return new Rejection(file, file, "question sans numéro, sans sujet ou sans auteur");
            yield break;
        }
        var (answer, closing) = (Day("textesReponse", "texteReponse"), Assemblee.Child(question, "cloture") ?? default);
        // Une question au Gouvernement est posée et reçoit sa réponse en séance, le même jour.
        var asked = Day("textesQuestion", "texteQuestion") ?? (Text(question, "type") == "QG" ? answer : null);
        var activity = new Activity(id, file, $"{char.ToUpperInvariant(type[0])}{type[1..]} n° {number}{(asked is null ? "" : $" du {asked}")} : {title}", Kind, title)
        {
            Starts = SourceDate.Parse(asked), Ends = SourceDate.Parse(answer ?? Text(closing, "dateCloture")),
            Status = answer is not null ? Answered : Text(closing, "libelleCloture") ?? Waiting,
            Details = Attributes(("numéro", number), ("type", type), ("thème", Text(topic, "rubrique")), ("ministre", Assemblee.Child(question, "minInt") is { } minister ? Text(minister, "developpe") ?? Text(minister, "abrege") : null),
                ("page", $"https://questions.assemblee-nationale.fr/q{term}/{term}-{number}{Text(question, "type")}.htm"))
        };
        yield return activity;
        if (!askers.TryGetValue(actor, out var person))
        {
            askers.Add(actor, person = new(actor, $"{file}, {actor}", actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
            yield return person;
        }
        yield return new Participation($"{id}:{actor}", $"{file}#/question/auteur", Asker, activity, Asker) { Person = person };

        // Un erratum ajoute un second texte : le premier donne la date.
        string? Day(string texts, string text) => Assemblee.Each(Assemblee.Child(question, texts, text), "").Select(t => Assemblee.Child(t.Item, "infoJO") is { } journal ? Text(journal, "dateJO") : null).FirstOrDefault(d => d is not null);
    }
}
