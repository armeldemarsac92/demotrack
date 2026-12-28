using System.Net;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Tests.Core;

internal sealed class FakeWeb : HttpMessageHandler
{
    internal Dictionary<string, string> Pages { get; } = [];
    internal Dictionary<string, byte[]> Files { get; } = [];
    internal List<string> Requests { get; } = [];
    // Le nombre de demandes à laisser d'abord sans réponse.
    internal int Silent { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add(url);
        if (Silent-- > 0)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        return Pages.TryGetValue(url, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            : Files.TryGetValue(url, out var bytes) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            : new HttpResponseMessage(url.EndsWith("/introuvable", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable);
    }
}

internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

// Un lecteur fictif, une ligne par fonction : « clé;prénom;nom;matricule;fonction;organisme;début ».
internal class FakeSource(string name, params RemoteFile[] files) : Source
{
    internal int Version { get; set; } = 1;
    // Ce qu'un nouveau lecteur extrait en plus : même clé, autre contenu.
    internal string? Added { get; init; }
    internal override string Name => name;
    internal override string License => "Licence ouverte 2.0";
    internal override int ReaderVersion => Version;
    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>(files);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var reader = new StreamReader(content);
        for (var number = 1; reader.ReadLine() is { } line; number++)
        {
            var locator = $"ligne {number}";
            if (line.Split(';') is not [var key, var given, var family, var id, var title, var office, var start])
            {
                yield return new Rejection(line, locator, "ligne incomplète");
                continue;
            }
            var attributes = Attributes(("ajout", Added));
            var person = new PersonMention(key, locator, line, $"{given} {family}", given, family)
                { Identifiers = id == "" ? [] : [new("essai", id)], Attributes = attributes };
            var org = new OrgMention(office, locator, line, office) { Attributes = attributes };
            var ballot = new Activity("scrutin", locator, line, "scrutin", "Scrutin fictif");
            yield return person;
            yield return org;
            yield return new Claim(key, locator, line, "fonction")
                { Person = person, Org = org, Title = title, Starts = SourceDate.Parse(start) };
            yield return ballot;
            yield return new Participation(key, locator, line, ballot, "votant") { Person = person, Value = "pour" };
        }
    }
}
