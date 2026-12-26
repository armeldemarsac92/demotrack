using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les rapports et les propositions de résolution du Parlement européen depuis 2019. Leur titre dit sur quoi porte un vote.
internal sealed class TextesEuropeens : Source
{
    internal const string Kind = "texte européen";
    // Le Parlement refuse les adresses trop longues.
    private const int AtOnce = 50;

    internal override string Name => "parlement-europeen-textes";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = new List<RemoteFile>();
        await foreach (var (year, documents) in VotesEuropeens.YearsAsync(client, "plenary-documents", "identifier", token))
            files.AddRange(documents.Select(d => Text(d, "identifier")).OfType<string>().Where(id => !id.StartsWith('Q')).Order(StringComparer.Ordinal).Chunk(AtOnce)
                .Select((ids, i) => new RemoteFile($"textes-{year}-{i + 1}", $"{VotesEuropeens.Api}plenary-documents/{string.Join(',', ids)}{VotesEuropeens.Format}&language=fr", Archived: ids.Length == AtOnce)));
        return files;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        foreach (var (document, i) in Items(json.RootElement, "data"))
        {
            var place = $"$.data[{i}]";
            var title = document.TryGetProperty("title_dcterms", out var titles) ? Text(titles, "fr") : null;
            // Une proposition commune n'a pas de numéro usuel dans ce fichier : « RC-9-2023-0123 » se cite « RC-B9-0123/2023 ».
            var number = Text(document, "label") ?? (Text(document, "identifier")?.Split('-') is ["RC", var term, var year, var order] ? $"RC-B{term}-{order}/{year}" : null);
            yield return number is not { } label || title is null ? new Rejection(place, place, "texte sans numéro ou sans titre français")
                : new Activity(label, place, $"{label}. {title}", Kind, title) { Starts = SourceDate.Parse(Text(document, "document_date")), Details = Attributes(("numéro", label)) };
        }
    }
}

// Les séances plénières du Parlement européen : présents, excusés et votes par appel nominal depuis janvier 2019.
// Seuls les élus de France sont nommés. Le décompte, lui, porte sur tous les votants.
internal sealed partial class VotesEuropeens : Source
{
    internal const string Api = "https://data.europarl.europa.eu/api/v2/", Format = "?format=application%2Fld%2Bjson";
    internal const string French = "élus de France", Counted = "liste ";
    private const string Sittings = "seances";
    private const int First = 2019;
    // Le Parlement corrige un vote dans les jours qui suivent : les dernières séances sont relues.
    private const int Recent = 12;

    private static readonly (string Position, string Name)[] Positions = [("pour", "favor"), ("contre", "against"), ("abstention", "abstention")];

    internal override string Name => "parlement-europeen-votes";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override int ReaderVersion => 2;

    // Les numéros des élus de France, et le titre de chaque texte voté.
    internal override string Keeping => $"""
        SELECT i->>'value' FROM core.person_mention m, jsonb_array_elements(m.identifiers) i WHERE m.source = 'parlement-europeen' AND i->>'authority' = 'europarl'
        UNION SELECT record_key || '|' || title FROM core.activity WHERE kind = '{TextesEuropeens.Kind}'
        """;

    // Year est le seul filtre du Parlement. Une année à venir n'a pas de réponse. Le jeu d'exemple rend la même liste pour toutes : seuls comptent les numéros de l'année.
    internal static async IAsyncEnumerable<(int Year, JsonElement[] Items)> YearsAsync(HttpClient client, string path, string id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        for (var year = First; year <= DateTime.UtcNow.Year; year++)
        {
            if (await client.GetStringAsync($"{Api}{path}{Format}&year={year}&offset=0&limit=5000", token) is not { Length: > 0 } text)
                continue;
            using var json = JsonDocument.Parse(text);
            if (Items(json.RootElement, "data").Select(i => i.Item).Where(i => Text(i, id)?.Contains($"-{year}-", StringComparison.Ordinal) is true).ToArray() is { Length: > 0 } items)
                yield return (year, items);
        }
    }

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var years = new List<int>();
        var voted = new List<string>();
        await foreach (var (year, sittings) in YearsAsync(client, "meetings", "activity_id", token))
        {
            years.Add(year);
            voted.AddRange(sittings.Where(s => Strings(s, "recorded_in_a_realization_of").Any(r => r.EndsWith("-RCV", StringComparison.Ordinal))).Select(s => Text(s, "activity_id")!));
        }
        voted.Sort(StringComparer.Ordinal);
        return [.. years.Select(y => new RemoteFile($"{Sittings}-{y}", $"{Api}meetings{Format}&year={y}&offset=0&limit=5000", Archived: voted.Count > 0 && y < Day(voted[^1]).Year)),
            .. voted.Select((id, i) => new RemoteFile(id, $"{Api}meetings/{id}/decisions{Format}&offset=0&limit=5000", Day(id), Archived: i < voted.Count - Recent))];

        static DateOnly Day(string id) => DateOnly.ParseExact(id[^10..], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var titles = edition.Kept.Select(k => k.Split('|', 2)).Where(k => k.Length == 2).GroupBy(k => k[0]).ToDictionary(g => g.Key, g => g.Select(k => k[1]).Min(StringComparer.Ordinal)!);
        var members = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        var parliament = new OrgMention("parlement-europeen", "$.data", "Parlement européen", "Parlement européen") { Kind = "assemblée", Identifiers = [Dila.EuropeanParliament] };
        var sittings = edition.ExternalId.StartsWith(Sittings, StringComparison.Ordinal);
        if (sittings)
            yield return parliament;
        foreach (var (item, i) in Items(json.RootElement, "data"))
        {
            var place = $"$.data[{i}]";
            if (!sittings && Last(Text(item, "decision_method")) != "VOTE_ELECTRONIC_ROLLCALL")
                continue;
            if (Text(item, "activity_id") is not { } id || Day(item) is not { } day || !item.TryGetProperty("activity_label", out var labels) || (Text(labels, "fr") ?? Text(labels, "mul") ?? Text(labels, "en")) is not { } label)
            {
                yield return new Rejection(place, place, sittings ? "séance sans date" : "vote sans date ou sans intitulé");
                continue;
            }
            // Un amendement devenu caduc garde sa ligne au procès-verbal, sans avoir été voté.
            if (!sittings && !Positions.Any(p => Text(item, "number_of_votes_" + p.Name) is not null || Voters(item, p.Name).Any()))
            {
                yield return new Rejection(id, place, "texte non mis aux voix");
                continue;
            }
            var activity = sittings ? Sitting(item, id, day, label, place) : Ballot(item, id, day, label, place, titles);
            yield return activity;
            if (sittings)
                yield return new Participation($"{id}:parlement-europeen", place, ReunionsAssemblee.Body, activity, ReunionsAssemblee.Body) { Org = parliament };
            foreach (var (number, role, value) in sittings ? Attendance(item) : Votes(item))
            {
                if (!edition.Kept.Contains(number))
                    continue;
                if (!members.TryGetValue(number, out var member))
                {
                    members.Add(number, member = new(number, place, number, "", "", "") { Identifiers = [new("europarl", number)] });
                    yield return member;
                }
                yield return new Participation($"{id}:{number}", place, $"Eurodéputé n° {number} : {value ?? role}", activity, role) { Person = member, Value = value };
            }
        }
    }

    private static Activity Sitting(JsonElement sitting, string id, string day, string label, string place) =>
        new(id, place, $"Séance plénière du {label.ToLowerInvariant()}", ReunionsAssemblee.Kind, "Séance plénière")
        {
            Starts = SourceDate.Parse(day), Status = ReunionsAssemblee.Held,
            Details = Attributes((ReunionsAssemblee.Type, ReunionsAssemblee.Sitting), (ReunionsAssemblee.List, Strings(sitting, "had_participant_person").Any() ? ReunionsAssemblee.Published : null))
        };

    // « A9-0250/2023 - Nathalie Colin-Oesterlé - Proposition de la Commission » : le titre du texte, s'il est connu, dit de quoi il s'agit.
    private static Activity Ballot(JsonElement vote, string id, string day, string label, string place, Dictionary<string, string> titles)
    {
        var cited = Reference().Match(label);
        var title = cited.Success && titles.TryGetValue(cited.Value, out var text) ? $"{text} ({label[cited.Index..]})" : label;
        var number = Text(vote, "notation_votingId") ?? id[(id.LastIndexOf('-') + 1)..];
        var minutes = Strings(vote, "recorded_in_a_realization_of").Select(r => Minutes().Match(r)).FirstOrDefault(m => m.Success)?.Value;
        return new(id, place, $"Vote n° {number} du {day} : {label}", ScrutinsAssemblee.Kind, title)
        {
            Starts = SourceDate.Parse(day), Status = Last(Text(vote, "decision_outcome")) switch { "ADOPTED" => "adopté", "REJECTED" => "rejeté", _ => null },
            Details = Attributes([("numéro", number), ("page", minutes is null ? "https://www.europarl.europa.eu/plenary/fr/votes.html" : $"https://www.europarl.europa.eu/doceo/document/{minutes}_FR.html"),
                ("type", "vote par appel nominal"), ("publication", French), .. Positions.Select(p => (p.Position, Text(vote, "number_of_votes_" + p.Name))),
                .. Positions.Select(p => (Counted + p.Position, (string?)Voters(vote, p.Name).Count().ToString(CultureInfo.InvariantCulture)))])
        };
    }

    private static IEnumerable<(string Number, string Role, string? Value)> Attendance(JsonElement sitting) =>
        Strings(sitting, "had_participant_person").Select(p => (Last(p)!, ReunionsAssemblee.Present, (string?)null)).Concat(Strings(sitting, "had_excused_person").Select(p => (Last(p)!, ReunionsAssemblee.Excused, (string?)null))).DistinctBy(p => p.Item1);

    // Un élu peut déclarer après coup ce qu'il voulait voter. Le résultat ne change pas : les deux sont dits.
    private static IEnumerable<(string Number, string Role, string? Value)> Votes(JsonElement vote)
    {
        var meant = Positions.SelectMany(p => Voters(vote, "intended_" + p.Name).Select(v => (Number: Last(v)!, Note: "a déclaré avoir voulu " + (p.Position == "abstention" ? "s'abstenir" : $"voter {p.Position}"))))
            .GroupBy(v => v.Number).ToDictionary(g => g.Key, g => g.First().Note);
        var cast = Positions.SelectMany(p => Voters(vote, p.Name).Select(v => (Number: Last(v)!, p.Position))).DistinctBy(v => v.Number).ToArray();
        return cast.Select(v => (v.Number, ScrutinsAssemblee.Voter, (string?)(meant.TryGetValue(v.Number, out var note) ? $"{v.Position}, {note}" : v.Position)))
            .Concat(meant.Where(m => cast.All(c => c.Number != m.Key)).Select(m => (m.Key, ScrutinsAssemblee.Voter, (string?)$"{Participation.NonVoter}, {m.Value}")));
    }

    // Début 2019, la liste publiée tient en un numéro vide : aucun votant n'est nommé.
    private static IEnumerable<string> Voters(JsonElement vote, string position) => Strings(vote, "had_voter_" + position).Where(v => Last(v) is not (null or ""));

    // En 2019, le jour d'une séance est écrit dans un autre champ, avec l'heure.
    private static string? Day(JsonElement item) => Text(item, "activity_date") ?? (item.TryGetProperty("eli-dl:activity_date", out var date) && Text(date, "@value") is { Length: >= 10 } value ? value[..10] : null);

    private static string? Last(string? path) => path?[(path.LastIndexOf('/') + 1)..];

    [GeneratedRegex(@"\b(?:RC-)?[A-Z]\d+-\d{4}/\d{4}\b")]
    private static partial Regex Reference();

    [GeneratedRegex(@"PV-\d+-\d{4}-\d{2}-\d{2}-RCV")]
    private static partial Regex Minutes();
}
