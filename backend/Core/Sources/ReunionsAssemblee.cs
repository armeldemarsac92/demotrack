using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les réunions de commission et les séances de l'Assemblée depuis juin 2017, avec leur ordre du jour.
// Le fichier de la XIVe législature n'est pas lu : il ne contient que des groupes d'études et des réunions déjà présentes dans celui de la XVe.
// La liste des présents, excusés et absents n'est gardée que si l'Assemblée la publie. Ne pas voter n'est pas être absent : les scrutins ne servent jamais ici.
internal sealed class ReunionsAssemblee : Source
{
    internal const string Kind = "réunion", Body = "organe réuni";
    internal const string Held = "Confirmé", List = "liste", Published = "publiée", Agenda = "ordre_du_jour", Type = "type", Committee = "commission", Sitting = "séance", Minutes = "compte_rendu";

    internal override string Name => "assemblee-reunions";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 4;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>(
        [
            new("15", folder + "15/vp/reunions/Agenda_XV.json.zip", Archived: true),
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
            foreach (var row in ReadMeeting(Assemblee.Child(json.RootElement, "reunion") ?? default, entry.FullName, edition.Date, members, bodies))
                yield return row;
        }
    }

    private static IEnumerable<Row> ReadMeeting(JsonElement meeting, string file, DateOnly read, Dictionary<string, PersonMention> members, Dictionary<string, OrgMention> bodies)
    {
        if (Text(meeting, "uid") is not { } id || Text(meeting, "timeStampDebut") is not { } start || Text(Assemblee.Child(meeting, "cycleDeVie") ?? default, "etat") is not { } status)
        {
            yield return new Rejection(file, file, "réunion sans date ou sans état");
            yield break;
        }
        // Une réunion à l'initiative d'un parlementaire n'est pas celle d'un organe de l'Assemblée.
        if (Text(meeting, "@xsi:type") is not ("seance_type" or "reunionCommission_type") || Text(meeting, "organeReuniRef") is not { } body)
            yield break;
        var sitting = Text(meeting, "@xsi:type") == "seance_type";
        var agenda = Assemblee.Each(Assemblee.Child(meeting, "ODJ", "convocationODJ", "item"), "").Select(i => i.Item.ToString().Trim())
            .Concat(Assemblee.Each(Assemblee.Child(meeting, "ODJ", "pointsODJ", "pointODJ"), "").Select(p => Text(p.Item, "objet"))).OfType<string>().Select(t => t.TrimStart(' ', '-', '–', '•')).Where(t => t.Length > 0).Distinct().ToArray();
        // Une réunion annulée n'a ni présents ni absents. Une liste où personne n'est présent n'a pas été remplie : elle ne dit rien.
        var listed = Assemblee.Each(Assemblee.Child(meeting, "participants", "participantsInternes", "participantInterne"), "").Select(p => (Actor: Text(p.Item, "acteurRef"), Presence: Text(p.Item, "presence"))).ToArray();
        var published = status == Held && listed.Any(p => p.Presence == Participation.Present);
        // Un député de deux commissions réunies ensemble y figure deux fois. Présent pour l'une, il l'est.
        var attendance = published ? listed.GroupBy(p => p.Actor).Select(g => (Actor: g.Key, Presence: new[] { Participation.Present, Participation.Excused, Participation.Absent }.FirstOrDefault(s => g.Any(p => p.Presence == s)))) : [];
        var locator = $"{file}, {id}";
        // « Nomination de rapporteurs sur : » se lit avec la ligne suivante.
        var title = agenda is [var first, var next, ..] && first.EndsWith(':') ? $"{first} {next}" : agenda.FirstOrDefault() ?? (sitting ? "Séance publique" : "Réunion sans ordre du jour publié");
        var activity = new Activity(id, locator, $"{(sitting ? "Séance" : "Réunion")} du {start[..10]} ({status}) : {string.Join(" ; ", agenda)}", Kind, title)
        {
            Starts = SourceDate.Parse(start), Status = status,
            Details = Attributes((Type, sitting ? Sitting : Committee), (List, published ? Published : null), (Agenda, string.Join('\n', agenda)), (Minutes, Text(meeting, "compteRenduRef")))
        };
        yield return activity;
        // Une audition prévue n'a pas encore eu lieu.
        if (!sitting && status == Held && activity.Starts?.Value <= read)
        {
            var points = Assemblee.Each(Assemblee.Child(meeting, "ODJ", "pointsODJ", "pointODJ"), "").Select(p => p.Item).ToArray();
            foreach (var row in AuditionsAssemblee.Write(activity, agenda, name => points.Where(p => Text(p, "objet")?.Contains(name, StringComparison.Ordinal) is true)
                .SelectMany(p => Assemblee.Each(Assemblee.Child(p, "dossiersLegislatifsRefs", "dossierRef"), "")).Select(d => d.Item.ToString()).FirstOrDefault()))
                yield return row;
        }
        // Le fichier ne nomme ni l'organe ni les députés : ils sont reliés par leur identifiant officiel.
        if (!bodies.TryGetValue(body, out var organ))
        {
            bodies.Add(body, organ = new($"organe:{body}", locator, body, "") { Identifiers = [new("assemblee:organe", body)] });
            yield return organ;
        }
        yield return new Participation($"{id}:{body}", locator, Body, activity, Body) { Org = organ };
        foreach (var (actor, presence) in attendance)
        {
            if (actor is null || presence is null)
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
