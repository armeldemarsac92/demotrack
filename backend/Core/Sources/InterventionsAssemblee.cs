using System.Globalization;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Une prise de parole : le point de l'ordre du jour, la partie du débat, qui parle, ce qui est dit, et où le lire.
internal sealed record Speech(string Topic, string Subject, string? Part, string Speaker, string Civility, string Given, string Family, string? Quality, string Text, string Page);

// Ce que disent les orateurs en séance publique. Un orateur qui parle plusieurs fois sur un même point n'y a qu'une intervention : la plus longue, avec le nombre de ses prises de parole.
internal static class Speeches
{
    internal const string Kind = "intervention", Speaker = "orateur en séance", Part = "partie", Turns = "prises_de_parole";
    // En dessous, ce sont des interruptions et des formules de séance.
    private const int Shortest = 200;
    private const int LongestExcerpt = 400;

    internal static IEnumerable<Row> Write(string sitting, string locator, SourceDate day, string authority, IEnumerable<Speech> speeches, Dictionary<string, PersonMention> speakers)
    {
        foreach (var turns in speeches.GroupBy(s => (s.Topic, s.Speaker)))
        {
            var said = turns.MaxBy(s => s.Text.Length)!;
            if (said.Text.Length < Shortest)
                continue;
            var (key, place) = ($"{sitting}:{said.Topic}:{said.Speaker}", $"{locator}, {said.Page[(said.Page.IndexOf('#') + 1)..]}");
            var excerpt = said.Text.Length <= LongestExcerpt ? said.Text : said.Text[..said.Text.LastIndexOf(' ', LongestExcerpt)] + " …";
            var activity = new Activity(key, place, excerpt, Kind, said.Subject)
            {
                Starts = day, Details = new Dictionary<string, string>(new[] { (Part, said.Part), (Turns, turns.Count().ToString(CultureInfo.InvariantCulture)), ("page", said.Page) }
                    .Where(d => d.Item2 is not null).Select(d => KeyValuePair.Create(d.Item1, d.Item2!)))
            };
            yield return activity;
            if (!speakers.TryGetValue(said.Speaker, out var person))
            {
                var name = $"{said.Given} {said.Family}".Trim();
                speakers.Add(said.Speaker, person = new(said.Speaker, place, said.Quality is null ? name : $"{name}, {said.Quality}", name, said.Given, said.Family)
                {
                    Civility = said.Civility, Identifiers = [new(authority, said.Speaker)]
                });
                yield return person;
            }
            yield return new Participation(key, place, excerpt, activity, Speaker) { Person = person, Value = said.Quality };
        }
    }

    // Une séance de questions traite un sujet par question : un ministre y répond à plusieurs.
    internal static (string Topic, string Subject, string? Part) Asked(string topic, string subject, string? part, string? place) =>
        part is not null && subject.StartsWith("Questions ", StringComparison.Ordinal) ? ($"{topic}-{place}", part, subject) : (topic, subject, part);

    internal static string Clean(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

// Les comptes rendus des séances de l'Assemblée depuis juin 2022. Avant, son serveur coupe le fichier : la DILA les publie (DebatsAssemblee). Les commissions n'y sont pas : l'Assemblée ne publie pas leurs comptes rendus en données ouvertes.
internal sealed class InterventionsAssemblee : Source
{
    private static readonly XNamespace Space = "http://schemas.assemblee-nationale.fr/referentiel";

    internal override string Name => "assemblee-interventions";
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([.. new[] { "17", "16" }.Select(l =>
            new RemoteFile(l, $"https://data.assemblee-nationale.fr/static/openData/repository/{l}/vp/syceronbrut/syseron.xml.zip", Archived: l != "17"))]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var speakers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".xml", StringComparison.Ordinal)))
        {
            using var stream = entry.Open();
            var report = XElement.Load(stream);
            var about = report.Element(Space + "metadonnees");
            if (report.Element(Space + "uid")?.Value is not { } id || about?.Element(Space + "dateSeance")?.Value is not { Length: >= 8 } date
                || SourceDate.Parse($"{date[..4]}-{date[4..6]}-{date[6..8]}") is not { } day)
            {
                yield return new Rejection(entry.FullName, entry.FullName, "compte rendu sans numéro ou sans date");
                continue;
            }
            var page = $"https://www.assemblee-nationale.fr/dyn/{edition.ExternalId}/comptes-rendus/seance/{id}";
            foreach (var row in Speeches.Write(id, entry.FullName, day, "assemblee", ReadSpeeches(report, about, page), speakers))
                yield return row;
        }
    }

    private static IEnumerable<Speech> ReadSpeeches(XElement report, XElement about, string page)
    {
        // Le sommaire donne l'intitulé de chaque point de l'ordre du jour.
        var topics = about.Descendants(Space + "sommaire1").Where(s => s.Attribute("valeur_pts_odj") is not null).GroupBy(s => s.Attribute("valeur_pts_odj")!.Value)
            .ToDictionary(g => g.Key, g => Named(g.First().Element(Space + "titreStruct")?.Element(Space + "intitule")));
        foreach (var turn in report.Descendants(Space + "paragraphe"))
        {
            // Deux orateurs dans un paragraphe : l'attribut ne dit pas qui parle. La qualité d'un seul orateur est parfois écrite dans une seconde entrée, à son numéro.
            var entries = turn.Elements(Space + "orateurs").Elements(Space + "orateur").ToArray();
            if (entries.DistinctBy(e => e.Element(Space + "id")?.Value).Count() != 1 || entries.Where(e => Named(e.Element(Space + "nom"))?.StartsWith('M') == true).ToArray() is not [var speaker] || turn.Attribute("id_acteur")?.Value is not ['P', 'A', ..] actor
                || turn.Attribute("id_syceron")?.Value is not { } anchor || Named(speaker.Element(Space + "nom"))?.Split(' ', 2) is not [("M." or "Mme" or "Mlle") and var civility, var name]
                || name is "le président" or "la présidente")
                continue;
            var parts = turn.Ancestors(Space + "point").Select(p => (Id: p.Attribute("id_syceron")?.Value, Title: Named(p.Element(Space + "texte"))))
                .Where(p => p.Title is not null && !p.Title.StartsWith("Suspension et reprise", StringComparison.Ordinal)).ToArray();
            var topic = turn.Attribute("valeur_ptsodj")?.Value ?? "";
            if ((topics.GetValueOrDefault(topic) ?? parts.LastOrDefault().Title) is not { } subject)
                continue;
            var part = parts.FirstOrDefault(p => p.Title != subject);
            (topic, subject, part.Title) = Speeches.Asked(topic, subject, part.Title, part.Id);
            // « M. Antoine Valentin (UDR) » : le groupe suit le nom.
            var (given, family) = Jorf.Split(name.Split(" (")[0]);
            yield return new(topic, subject, part.Title, actor, civility, given, family, Named(speaker.Element(Space + "qualite")), Named(turn.Element(Space + "texte")) ?? "", $"{page}#{anchor}");
        }
    }

    // Un retour à la ligne sépare deux phrases.
    private static string? Named(XElement? element) => element is null ? null
        : Speeches.Clean(string.Concat(element.DescendantNodes().Select(n => n is XText text ? text.Value : n is XElement { Name.LocalName: "br" } ? " " : ""))) is { Length: > 0 } said ? said : null;
}
