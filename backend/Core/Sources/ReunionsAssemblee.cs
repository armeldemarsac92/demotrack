using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les réunions de commission et les séances de l'Assemblée depuis la XIVe législature, avec leur ordre du jour.
// La liste des présents, excusés et absents n'est gardée que si l'Assemblée la publie. Ne pas voter n'est pas être absent : les scrutins ne servent jamais ici.
internal sealed class ReunionsAssemblee : Source
{
    internal const string Kind = "réunion", Body = "organe réuni";
    internal const string Present = "présent", Excused = "excusé", Absent = "absent";
    internal const string Held = "Confirmé", List = "liste", Published = "publiée", Agenda = "ordre_du_jour", Type = "type", Committee = "commission", Sitting = "séance";

    internal override string Name => "assemblee-reunions";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>(
        [
            new("14", folder + "14/vp/reunions/Agenda_XIV.json.zip", Archived: true), new("15", folder + "15/vp/reunions/Agenda_XV.json.zip", Archived: true),
            new("16", folder + "16/vp/reunions/Agenda.json.zip", Archived: true), new("17", folder + "17/vp/reunions/Agenda.json.zip")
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
        var members = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            // La XIVe législature tient dans un seul fichier, les suivantes ont un fichier par réunion.
            var meetings = Assemblee.Child(json.RootElement, "reunions", "reunion") ?? Assemblee.Child(json.RootElement, "reunion");
            foreach (var (meeting, _) in Assemblee.Each(meetings, ""))
                foreach (var row in ReadMeeting(meeting, entry.FullName, members, bodies))
                    yield return row;
        }
    }

    private static IEnumerable<Row> ReadMeeting(JsonElement meeting, string file, Dictionary<string, PersonMention> members, Dictionary<string, OrgMention> bodies)
    {
        if (Text(meeting, "uid") is not { } id || Text(meeting, "timeStampDebut") is not { } start || Text(Assemblee.Child(meeting, "cycleDeVie") ?? default, "etat") is not { } status)
        {
            yield return new Rejection(file, file, "réunion sans date ou sans état");
            yield break;
        }
        // « IDS » : une séance. Les groupes d'études et les réunions sans organe ne sont pas des réunions de commission.
        var sitting = id.Contains("IDS", StringComparison.Ordinal);
        if (Text(meeting, "organeReuniRef") is not { } body && !sitting || Text(meeting, "@xsi:type") == "reunionInitParlementaire_type")
            yield break;
        body = Text(meeting, "organeReuniRef");
        var agenda = Assemblee.Each(Assemblee.Child(meeting, "ODJ", "convocationODJ", "item"), "").Select(i => i.Item.ToString().Trim())
            .Concat(Assemblee.Each(Assemblee.Child(meeting, "ODJ", "pointsODJ", "pointODJ"), "").Select(p => Text(p.Item, "objet"))).OfType<string>().Where(t => t.Length > 0).Distinct().ToArray();
        // Une réunion annulée n'a ni présents ni absents.
        var attendance = status != Held ? [] : Assemblee.Each(Assemblee.Child(meeting, "participants", "participantsInternes", "participantInterne"), "").Select(p => p.Item).ToArray();
        var locator = $"{file}, {id}";
        var title = agenda.FirstOrDefault() ?? (sitting ? "Séance publique" : "Réunion sans ordre du jour publié");
        var activity = new Activity(id, locator, $"{(sitting ? "Séance" : "Réunion")} du {start[..10]} ({status}) : {string.Join(" ; ", agenda)}", Kind, title)
        {
            Starts = SourceDate.Parse(start), Status = status,
            Details = Attributes((Type, sitting ? Sitting : Committee), (List, attendance.Length > 0 ? Published : null), (Agenda, string.Join('\n', agenda)), ("compte_rendu", Text(meeting, "compteRenduRef")))
        };
        yield return activity;
        if (body is not null)
        {
            if (!bodies.TryGetValue(body, out var organ))
            {
                bodies.Add(body, organ = new($"organe:{body}", locator, body, "") { Identifiers = [new("assemblee:organe", body)] });
                yield return organ;
            }
            yield return new Participation($"{id}:{body}", locator, Body, activity, Body) { Org = organ };
        }
        foreach (var listed in attendance)
        {
            if (Text(listed, "acteurRef") is not { } actor || Text(listed, "presence") is not (Present or Excused or Absent) || Text(listed, "presence") is not { } presence)
            {
                yield return new Rejection(id, file, "présence sans identifiant ou sans valeur");
                continue;
            }
            if (!members.TryGetValue(actor, out var member))
            {
                members.Add(actor, member = new(actor, $"{file}, {actor}", actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
                yield return member;
            }
            yield return new Participation($"{id}:{actor}", $"{locator}, {actor}", presence, activity, presence) { Person = member };
        }
    }
}
