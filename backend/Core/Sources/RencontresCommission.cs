using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les rencontres que la Commission européenne publie : ses membres, leurs cabinets et ses directions, avec des représentants d'intérêts.
// Seulement celles où figure un inscrit français du registre de transparence. Les autres organismes reçus restent un texte de l'activité.
internal sealed class RencontresCommission : Source
{
    internal const string Kind = "rencontre à la Commission européenne";
    internal const string Received = "reçu";
    internal const string Host = "représentant de la Commission";
    internal const string Service = "service", Place = "lieu", Others = "autres_organismes";

    internal override string Name => "rencontres-commission";
    internal override string License => "CC BY 4.0 · Commission européenne";
    internal override int ReaderVersion => 1;
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override string Keeping => AccreditationsEuropeennes.Registrants;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([.. new[] { "commissionrepresentatives1419", "commissionrepresentatives1924", "commissionrepresentatives2429", "directorgenerals" }
            .Select(name => new RemoteFile(name, $"https://ec.europa.eu/transparency-initiative/meetings/data/meetings/dataxml?name=meetings{name}"))]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var xml = XmlReader.Create(content);
        xml.MoveToContent();
        return SourceDate.Parse(xml.GetAttribute("file_generated_on"))?.Value;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        // La même rencontre est écrite une fois par directeur présent. Elle n'a pas de numéro : son jour, son service, son sujet et ses invités la désignent.
        foreach (var same in Meetings(content).Where(m => m.Guests.Any(g => edition.Kept.Contains(g.Code))).GroupBy(m => m.Key))
        {
            var meeting = same.First();
            var hosts = same.SelectMany(m => m.Hosts).DistinctBy(h => Names.Label(h.Name)).ToArray();
            var (guests, others) = (meeting.Guests.Where(g => edition.Kept.Contains(g.Code)).DistinctBy(g => g.Code).ToArray(), meeting.Guests.Where(g => !edition.Kept.Contains(g.Code)).Select(g => g.Name).Distinct().ToArray());
            var excerpt = $"{meeting.On}, {meeting.Service}. {meeting.Subject}. Reçus : {string.Join(", ", meeting.Guests.Select(g => g.Name).Distinct())}. Pour la Commission : {string.Join(", ", hosts.Select(h => $"{h.Name} ({h.Title})"))}";
            var activity = new Activity(same.Key, meeting.Locator, excerpt, Kind, meeting.Subject)
            {
                Starts = SourceDate.Parse(meeting.On),
                Details = Attributes((Service, meeting.Service), (Place, meeting.Where), (Others, others.Length == 0 ? null : string.Join(Lobbying.Separator, others)))
            };
            yield return activity;
            foreach (var guest in guests)
            {
                var organization = RegistreEuropeen.Organization(guest.Code, guest.Name, null);
                if (known.Add(organization.Key))
                    yield return organization;
                yield return new Participation($"{same.Key}:{guest.Code}", meeting.Locator, excerpt, activity, Received) { Org = organization };
            }
            foreach (var host in hosts)
            {
                // Le premier mot est le prénom : la Commission n'écrit qu'un nom complet.
                var (given, family) = host.Name.Split(' ', 2) is [var first, var rest] ? (first, rest) : ("", host.Name);
                var person = new PersonMention($"{Ids.From(Names.Label(host.Name)):N}", meeting.Locator, excerpt, host.Name, given, family);
                if (known.Add(person.Key))
                    yield return person;
                yield return new Participation($"{same.Key}:{person.Key}", meeting.Locator, excerpt, activity, Host) { Person = person, Value = host.Title };
            }
        }
    }

    private sealed record Meeting(string Key, string Locator, string On, string Service, string Subject, string? Where, (string Name, string Code)[] Guests, (string Name, string Title)[] Hosts);

    private static IEnumerable<Meeting> Meetings(Stream content)
    {
        using var xml = XmlReader.Create(content, new() { IgnoreWhitespace = true });
        xml.MoveToContent();
        for (var number = 0; !xml.EOF;)
        {
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "meeting")
            {
                xml.Read();
                continue;
            }
            var item = (XElement)XNode.ReadFrom(xml);
            number++;
            if (Clean(item, "date") is not { } on || (Clean(item, "cabinet") ?? Clean(item, "dgname")) is not { } service || Clean(item, "subject") is not { } subject)
                continue;
            var guests = item.Descendants("entity").Select(e => (Name: Clean(e, "name"), Code: Clean(e, "id"))).Where(e => e is ({ }, { })).Select(e => (e.Name!, e.Code!)).ToArray();
            yield return new(Ids.From([on, service, subject, .. guests.Select(g => g.Item2).Order(StringComparer.Ordinal)]).ToString("N"), $"rencontre {number}", on, service, subject, Clean(item, "location"), guests,
                [.. item.Descendants("representative").Select(r => (Name: Clean(r, "name"), Title: Clean(r, "title"))).Where(r => r.Name is not null).Select(r => (r.Name!, r.Title ?? ""))]);
        }
    }

    private static string? Clean(XElement item, string name) =>
        item.Element(name)?.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } words ? string.Join(' ', words) : null;
}
