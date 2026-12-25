using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Llm;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed partial class BatchesTests
{
    [Fact]
    public async Task APaidAnswerIsNeverAskedAgain()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = new FakeProvider();
        var batches = new Batches(fixture.Database.Source, provider, fixture.Clock);

        Assert.Equal((0, 2, 2), Counts(await batches.AskAsync([Ask("a"), Ask("b"), Ask("a")], default)));
        Assert.Equal((0, 0, 2), Counts(await batches.AskAsync([Ask("a"), Ask("b")], default)));
        provider.Answer("a");
        provider.Answer("b", null);
        var asked = await batches.AskAsync([Ask("a"), Ask("b")], default);
        Assert.Equal("réponse", Assert.Single(asked.Answers).Value.GetProperty("choix").GetString());
        // « b » a une réponse illisible : elle est payée, donc jamais reposée.
        Assert.Equal((1, 0, 0), Counts(asked));
        Assert.Single(provider.Lots);
        // Une autre consigne est une autre question.
        Assert.Equal(1, (await batches.AskAsync([Ask("a") with { PromptVersion = "2" }], default)).Sent);
    }

    [Theory]
    [InlineData(true, 1)]   // La création a réussi, l'accusé s'est perdu : le lot est retrouvé.
    [InlineData(false, 2)]  // L'envoi n'est jamais parti : la question est reposée, une heure plus tard.
    public async Task AStopDuringALotIsResumedWithoutPayingTwice(bool created, int lots)
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = new FakeProvider { Failure = created ? "après" : "avant" };
        await Assert.ThrowsAsync<HttpRequestException>(() => new Batches(fixture.Database.Source, provider, fixture.Clock).AskAsync([Ask("a")], default));

        provider.Failure = null;
        var batches = new Batches(fixture.Database.Source, provider, fixture.Clock);
        Assert.Equal(0, (await batches.AskAsync([Ask("a")], default)).Sent);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(2);
        Assert.Equal(created ? 0 : 1, (await batches.AskAsync([Ask("a")], default)).Sent);
        provider.Answer("a");
        Assert.Single((await batches.AskAsync([Ask("a")], default)).Answers);
        Assert.Equal(lots, provider.Attempts);
        Assert.Single(provider.Lots);
    }

    [Fact]
    public async Task ALotThatCouldExceedTheDailyLimitIsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = new FakeProvider { Cost = 6m };
        var batches = new Batches(fixture.Database.Source, provider, fixture.Clock);
        Assert.Equal((1, 0), ((await batches.AskAsync([Ask("a")], default)) is var first ? (first.Sent, first.Refused) : default));
        Assert.Equal((0, 1), ((await batches.AskAsync([Ask("b")], default)) is var second ? (second.Sent, second.Refused) : default));
        // Le coût réel remplace le coût maximal.
        provider.Answer("a", cost: 1m);
        Assert.Equal(1, (await batches.AskAsync([Ask("b")], default)).Sent);
        Assert.Equal(1, (await batches.AskAsync([Ask("c")], default)).Refused);
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        Assert.Equal(1, (await batches.AskAsync([Ask("c")], default)).Sent);
    }

    // Du nom cité à la fiche : la question part, la réponse sert au calcul suivant.
    [Fact]
    public async Task AnAnsweredDilemmaIdentifiesTheOrganizationInTheNextBuild()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("hatvp", new(2026, 12, 1), "1;Alix;Fictive;;Directrice;Exemple;2020-01-01");
        await fixture.DeliverAsync("entreprises", new(2026, 12, 1), "2;Bo;Fictif;;Gérant;Autre;2020-01-01");
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers, attributes)
            SELECT gen_random_uuid(), source, 'exemple:' || s, s, document_id, 'l', 'e', first_seen, last_seen, 'EXEMPLE', jsonb_build_array(jsonb_build_object('authority', 'siren', 'value', s)), '{"nom_demande":"exemple"}'
            FROM core.org_mention, unnest(ARRAY['111111118', '222222226']) s WHERE source = 'entreprises'
            """);
        var provider = new FakeProvider();
        Assert.Equal(1, (await Dilemma.AskAsync(fixture.Database.Source, provider, fixture.Clock, default)).Sent);
        var input = provider.Lots.Values.Single().Values.Single().Input;
        Assert.DoesNotContain("Fictive", input);
        await fixture.BuildAsync();
        Assert.Empty(await fixture.ReadAsync<string>("SELECT siren FROM live.org WHERE siren IS NOT NULL"));
        provider.Answer(input, """{"choix":"222222226"}""");
        await Dilemma.AskAsync(fixture.Database.Source, provider, fixture.Clock, default);
        await fixture.BuildAsync();
        Assert.Equal(["222222226"], await fixture.ReadAsync<string>("SELECT siren FROM live.org WHERE siren IS NOT NULL"));
        var first = await fixture.DumpAsync("live");
        await fixture.BuildAsync();
        Assert.Equal(first, await fixture.DumpAsync("live"));
    }

    // La limite reste de 10 $ : seule la réservation suit le coût constaté.
    [Fact]
    public async Task AfterEnoughAnswersTwiceTheirMeanCostIsReserved()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = new FakeProvider { Cost = 0.01m };
        var batches = new Batches(fixture.Database.Source, provider, fixture.Clock);
        var first = Enumerable.Range(0, 500).Select(i => Ask($"a{i}")).ToArray();
        Assert.Equal(500, (await batches.AskAsync(first, default)).Sent);
        foreach (var question in first)
            provider.Answer(question.Input, cost: 0.001m);
        // 0,50 $ dépensés. Au coût maximal, 950 questions entreraient encore, donc aucun lot de mille.
        var asked = await batches.AskAsync([.. Enumerable.Range(0, 6_000).Select(i => Ask($"b{i}"))], default);
        Assert.Equal((4_000, 2_000), (asked.Sent, asked.Refused));
    }

    // Le contrat d'OpenAI, rejoué : envoi du fichier, création du lot, relève du résultat.
    [Fact]
    public async Task OpenAiReceivesOneLinePerQuestionAndItsRealCostIsKept()
    {
        await using var fixture = await Fixture.CreateAsync();
        var web = new FakeOpenAi();
        var provider = new OpenAi(new HttpClient(web), "clé", "projet", europe: true);
        var batches = new Batches(fixture.Database.Source, provider, fixture.Clock);
        await batches.AskAsync([Ask("Régie des eaux")], default);
        var line = JsonElement.Parse(web.File!);
        Assert.Equal("Régie des eaux", line.GetProperty("body").GetProperty("input").GetString());
        Assert.False(line.GetProperty("body").GetProperty("store").GetBoolean());
        Assert.All(web.Paths, p => Assert.StartsWith("https://eu.api.openai.com/v1/", p));

        web.Finished = true;
        Assert.Equal("aucun", Assert.Single((await batches.AskAsync([Ask("Régie des eaux")], default)).Answers).Value.GetProperty("choix").GetString());
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        // 1 000 jetons lus et 100 écrits, au tarif des lots en Europe.
        Assert.Equal(0.0000825m, await db.ExecuteScalarAsync<decimal>("SELECT cost_usd FROM core.llm_answer"));
    }

    [Fact]
    public void ATextPricedAtTheLongRateIsRefusedBeforeSending() =>
        Assert.Throws<ArgumentException>(() => new OpenAi(new HttpClient(), "clé", "projet", europe: true).Bound(Ask(new string('a', 272_001))));

    private static Question Ask(string input) => new("1", "Choisir.", input, """{"type":"object"}""", 200);
    private static (int, int, int) Counts(Asked asked) => (asked.Answers.Count, asked.Sent, asked.Waiting);

    internal sealed class FakeProvider : IBatchProvider
    {
        internal Dictionary<Guid, Dictionary<string, Question>> Lots { get; } = [];
        private readonly Dictionary<string, Reply> replies = [];
        internal string? Failure { get; set; }
        internal decimal Cost { get; init; } = 0.01m;
        internal int Attempts { get; private set; }
        public string Model => "essai";
        public decimal Bound(Question question) => Cost;

        internal void Answer(string input, string? answer = """{"choix":"réponse"}""", decimal cost = 0.001m)
        {
            var id = Lots.Values.SelectMany(l => l).Last(q => q.Value.Input == input).Key;
            replies[id] = new(id, answer, cost);
        }

        public Task SubmitAsync(Guid lot, IReadOnlyDictionary<string, Question> questions, CancellationToken token)
        {
            Attempts++;
            if (Failure != "avant")
                Lots.Add(lot, questions.ToDictionary());
            return Failure is null ? Task.CompletedTask : throw new HttpRequestException("coupure");
        }

        public Task<Lot?> FindAsync(Guid lot, CancellationToken token) =>
            Task.FromResult(Lots.TryGetValue(lot, out var questions)
                ? new Lot(questions.Keys.All(replies.ContainsKey), [.. questions.Keys.Where(replies.ContainsKey).Select(k => replies[k])]) : null);
    }

    private sealed partial class FakeOpenAi : HttpMessageHandler
    {
        private const string Body = """{"output":[{"type":"message","content":[{"type":"output_text","text":"{\"choix\":\"aucun\"}"}]}],"usage":{"input_tokens":1000,"output_tokens":100}}""";
        internal string? File { get; private set; }
        internal List<string> Paths { get; } = [];
        internal bool Finished { get; set; }
        private string? batch;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.ToString());
            var sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("POST", "/v1/files"):
                    File = Line().Match(sent).Value;
                    return Reply("""{"id":"file-1"}""");
                case ("POST", "/v1/batches"):
                    batch = JsonElement.Parse(sent).GetProperty("metadata").GetRawText();
                    return Reply("""{"id":"batch-1","status":"validating"}""");
                case ("GET", "/v1/batches"):
                    return Reply($$"""{"data":[{"id":"batch-1","status":"{{(Finished ? "completed" : "in_progress")}}","metadata":{{batch}},"output_file_id":"file-2"}],"has_more":false}""");
                default:
                    return Reply($$"""{"custom_id":{{JsonElement.Parse(File!).GetProperty("custom_id").GetRawText()}},"response":{"status_code":200,"body":""" + Body + "}}");
            }
        }

        private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        [GeneratedRegex(@"^\{""custom_id"".*\}(?=\r?$)", RegexOptions.Multiline)]
        private static partial Regex Line();
    }
}
