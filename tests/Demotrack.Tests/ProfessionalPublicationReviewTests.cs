using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Demotrack.Canonical.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ProfessionalPublicationReviewTests
{
    [Fact]
    public void ConfirmedAttributionSurvivesUnrelatedAbstentionsAndConflicts()
    {
        string[] passages =
        [
            "Alice Exemple est directrice du Cabinet A.",
            "Bruno Exemple est présenté comme futur directeur du Cabinet B.",
            "Claire Exemple est responsable de Cabinet C ou Cabinet D.",
            "David Exemple est conseiller du Cabinet E, mais n'exerce plus cette fonction."
        ];
        var raw = passages.Select((text, i) => new RawFact(text, [new(i + 1, text)])).ToArray();
        NormalizedFact[] facts =
        [
            new(1, "exercice", "affirme", "Alice Exemple", "directrice", "Cabinet A"),
            new(2, "exercice", "affirme", "Bruno Exemple", "directeur", "Cabinet B"),
            new(3, "exercice", "affirme", "Claire Exemple", "responsable", "Cabinet C"),
            new(3, "exercice", "affirme", "Claire Exemple", "responsable", "Cabinet D"),
            new(4, "exercice", "affirme", "David Exemple", "conseiller", "Cabinet E")
        ];
        DecisionReview Confirm(int passage, string name, string role, string organization) =>
            new(name + " Exemple", "confirmed", raw[passage - 1].Citations, passage, role, organization,
                Prenom: name, Nom: "Exemple");
        var unknown = new DecisionReview("Bruno Exemple", "unknown", [], 2);
        var answers = new Dictionary<(string Holder, int Passage), DecisionReview[]>
        {
            [("Alice Exemple", 1)] = [Confirm(1, "Alice", "directrice", "Cabinet A")],
            [("Bruno Exemple", 2)] = [unknown],
            [("Claire Exemple", 3)] = [Confirm(3, "Claire", "responsable", "Cabinet C"), Confirm(3, "Claire", "responsable", "Cabinet D")],
            [("David Exemple", 4)] = [Confirm(4, "David", "conseiller", "Cabinet E"),
                new("David Exemple", "contradicted", raw[3].Citations, 4, "conseiller", Negation: "n'exerce plus")]
        };

        Assert.Equal(4, ProfessionalPublication.AffiliationQuestions(passages, facts, raw, false).Length);
        var person = Assert.Single(ProfessionalPublication.ResolveAffiliations(passages, facts, raw, false, answers)!);
        Assert.Equal("Alice", person.GivenName);
        Assert.Equal(1, Assert.Single(person.Facts).Index);

        answers.Remove(("Bruno Exemple", 2));
        var partial = Assert.Single(ProfessionalPublication.ResolveAffiliations(passages, facts, raw, false, answers));
        Assert.Equal("Alice", partial.GivenName);
        answers[("Alice Exemple", 1)] = [new("Alice Exemple", "unknown", [], 1)];
        Assert.Empty(ProfessionalPublication.ResolveAffiliations(passages, facts, raw, false, answers));
    }

    [Fact]
    public void ContradictoryNamePartsAtTheSameOccurrenceCannotElectTheFirstRole()
    {
        const string holder = "Marie Anne Martin";
        const string text = "Marie Anne Martin est directrice du Cabinet A et administratrice du Cabinet C.";
        RawFact[] raw = [new(text, [new(1, text)])];
        NormalizedFact[] facts =
        [
            new(1, "exercice", "affirme", holder, "directrice", "Cabinet A"),
            new(1, "exercice", "affirme", holder, "administratrice", "Cabinet C")
        ];
        var answers = new Dictionary<(string Holder, int Passage), DecisionReview[]>
        {
            [(holder, 1)] =
            [
                new(holder, "confirmed", [new(1, text)], 1, "directrice", "Cabinet A", Prenom: "Marie Anne", Nom: "Martin"),
                new(holder, "confirmed", [new(1, text)], 1, "administratrice", "Cabinet C", Prenom: "Marie", Nom: "Anne Martin")
            ]
        };
        Assert.Empty(ProfessionalPublication.ResolveAffiliations([text], facts, raw, false, answers));
        Assert.Empty(ProfessionalPublication.ResolveAffiliations([text], [.. facts.Reverse()], raw, false, answers));
    }

    [Fact]
    public void AnUnavailableReadingOfTheSameWordsHoldsOnlyTheOverlappingAttribution()
    {
        const string first = "Marie Anne Martin, directrice de Cabinet A.";
        const string second = "Bruno Exemple, directeur de Cabinet B.";
        string[] passages = [first, second];
        RawFact[] raw = [new(first, [new(1, first)]), new(second, [new(2, second)])];
        NormalizedFact[] facts =
        [
            new(1, "exercice", "affirme", "Marie Anne Martin", "directrice", "Cabinet A"),
            new(1, "exercice", "affirme", "Anne Martin", "directrice", "Cabinet A"),
            new(2, "exercice", "affirme", "Bruno Exemple", "directeur", "Cabinet B")
        ];
        var answers = new Dictionary<(string Holder, int Passage), DecisionReview[]>
        {
            [("Marie Anne Martin", 1)] = [new("Marie Anne Martin", "confirmed", [new(1, first)], 1,
                "directrice", "Cabinet A", Prenom: "Marie Anne", Nom: "Martin")],
            [("Bruno Exemple", 2)] = [new("Bruno Exemple", "confirmed", [new(2, second)], 2,
                "directeur", "Cabinet B", Prenom: "Bruno", Nom: "Exemple")]
        };
        Assert.Equal(3, ProfessionalPublication.AffiliationQuestions(passages, facts, raw, false).Length);
        Assert.Equal("Bruno", Assert.Single(ProfessionalPublication.ResolveAffiliations(passages, facts, raw, false, answers)).GivenName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HomonymsRemainDistinctWhileRolesAtTheSameNameOccurrenceStayTogether(bool samePassage)
    {
        const string holder = "Alice Exemple";
        const string first = "Alice Exemple est directrice du Cabinet A et administratrice du Cabinet C.";
        const string second = "Alice Exemple est conseillère du Cabinet B.";
        string[] passages = samePassage ? [first + " " + second] : [first, second];
        RawFact[] raw =
        [
            new(first, [new(1, first)]),
            new(second, [new(samePassage ? 1 : 2, second)])
        ];
        NormalizedFact[] facts =
        [
            new(1, "exercice", "affirme", holder, "directrice", "Cabinet A"),
            new(2, "exercice", "affirme", holder, "conseillère", "Cabinet B"),
            new(1, "exercice", "affirme", holder, "administratrice", "Cabinet C")
        ];
        DecisionReview Confirm(NormalizedFact fact) => new(holder, "confirmed", raw[fact.N - 1].Citations,
            raw[fact.N - 1].Citations[0].Passage, fact.Fonction, fact.Organisme, Prenom: "Alice", Nom: "Exemple");
        var answers = facts.Select(Confirm).GroupBy(d => (holder, d.Passage))
            .ToDictionary(g => (g.Key.holder, g.Key.Passage), g => g.ToArray());

        foreach (var proposed in new[] { facts, facts.Reverse().ToArray() })
        {
            var people = ProfessionalPublication.ResolveAffiliations(passages, proposed, raw, false, answers)!;
            Assert.Collection(people,
                person => Assert.Equal(new[] { "Cabinet C", "Cabinet A" }, person.Facts.Select(f => f.Organization)),
                person => Assert.Equal("Cabinet B", Assert.Single(person.Facts).Organization));
            Assert.All(people, person =>
            {
                Assert.Equal("Alice", person.GivenName);
                Assert.Equal("Exemple", person.FamilyName);
            });
        }
    }

    [PostgreSqlFact]
    public Task DatedPublicationMapsHomonymousRolesToDistinctPersons() => WithDatabase(async (dataSource, db) =>
    {
        const string holder = "Alice Marie Exemple";
        const string source = "fixture-journal";
        const string externalId = "fixture-homonyms";
        string[] passages = ["Alice Marie Exemple est directrice du Cabinet A.", "Alice Marie Exemple est conseillère du Cabinet B."];
        var digest = DocumentExtraction.Digest(string.Join("\n", passages));
        var raw = passages.Select((text, i) => new RawFact(text, [new(i + 1, text)])).ToArray();
        NormalizedFact[] facts =
        [
            new(1, "exercice", "affirme", holder, "directrice", "Cabinet A"),
            new(2, "exercice", "affirme", holder, "conseillère", "Cabinet B"),
            new(1, "exercice", "affirme", "Marie Exemple", "directrice", "Cabinet A")
        ];
        string Lines<T>(IEnumerable<T> rows) =>
            string.Join("\n", rows.Select(row => JsonSerializer.Serialize(row, JsonSerializerOptions.Web)));
        string Confirm(NormalizedFact fact) => Lines([new DecisionReview(holder, "confirmed", raw[fact.N - 1].Citations,
            fact.N, fact.Fonction, fact.Organisme, Prenom: "Alice Marie", Nom: "Exemple")]);
        var abstention = Lines([new DecisionReview("Marie Exemple", "unknown", [], 1)]);
        using var http = new HttpClient(new Replies(Lines(raw), Lines(facts), Confirm(facts[0]), Confirm(facts[1]), abstention));
        var luna = new LunaResponses(http, "test", "qualification", false);
        var config = new ConfigurationManager();
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = source + ":" + externalId;
        config[grant + "Sha256"] = digest;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        config[grant + "Destination"] = luna.Destination;
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        await using var services = new ServiceCollection().AddSingleton(dataSource).AddSingleton<IConfiguration>(config)
            .AddSingleton(new ProfessionalPublisher(source, _ => { }, ProfessionalPublication.Attribution.Dated))
            .AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var document = new SourceDocument("edition", "Revue fictive", "Publication", externalId,
            "https://revue.example/article", "Article fictif", "2026-12-20T00:00:00Z", "2026-12-01",
            "fixture", "Test", digest);
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source,
            new(document, passages, ["paragraphe 1", "paragraphe 2"], []), default));
        var result = await ProfessionalPublication.ResumeAsync(services, source, default);
        Assert.Equal("accepted", result?.Outcome);
        Assert.Equal(6, result?.Observations);
        var roles = (await db.QueryAsync<(string Person, string Employer, string Title)>("""
            SELECT p.person_key, org.display_name, p.title
            FROM ingestion.position_observation p
            JOIN ingestion.organization_observation org ON org.batch_id = p.batch_id AND org.source_entity_id = p.organization_key
            ORDER BY org.display_name
            """)).ToArray();
        Assert.Collection(roles,
            role => Assert.Equal(("Cabinet A", "directrice"), (role.Employer, role.Title)),
            role => Assert.Equal(("Cabinet B", "conseillère"), (role.Employer, role.Title)));
        Assert.NotEqual(roles[0].Person, roles[1].Person);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.person_observation WHERE given_name = 'Alice Marie' AND family_name = 'Exemple'
            """));

        // Only the first attribution relies on the competing reading of the same words.
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE knowledge.document_analysis_binding b SET withdrawn_at = statement_timestamp()
            FROM knowledge.document_analysis_attempt a WHERE a.id = b.attempt_id AND a.contract_version = 'verified-decisions-v1'
              AND (a.request_json::jsonb->>'input')::jsonb->'proposition'->>'titulaire' = 'Marie Exemple'
            """));
        Assert.Equal("conseillère", await db.QuerySingleAsync<string>("""
            SELECT role.title FROM ingestion.position_observation role
            JOIN ingestion.public_observation proof ON proof.id = role.observation_id
            """));
    });

    [Fact]
    public void PublisherIdentityRequiresWholeIndependentResponseAndTheExactSite()
    {
        const string holder = "Cabinet Exemple";
        const string siren = "123456789";
        string[] passages = ["Le site est édité par Cabinet Exemple, SIREN 123 456 789.", "L'hébergeur est Cabinet Exemple, SIREN 123 456 789."];
        var citation = new RawCitation(1, passages[0]);
        var publisher = new DecisionReview(holder, "confirmed", [citation], 1, "123 456 789");
        var anchored = JsonSerializer.Serialize(new[] { publisher }, JsonSerializerOptions.Web);
        var line = JsonSerializer.Serialize(publisher, JsonSerializerOptions.Web);
        string Response(string status, string content) => JsonSerializer.Serialize(new
        {
            model = LunaResponses.Model,
            status,
            output = new[] { new { type = "message", role = "assistant", status, content = new[] { new { type = "output_text", text = content } } } }
        });

        var complete = ProfessionalPublication.CompleteDecision(Response("completed", line), anchored, passages, holder, 1);
        Assert.NotNull(complete);
        Assert.True(ProfessionalPublication.PublisherConfirms(complete!, passages, holder, siren, citation));
        Assert.False(ProfessionalPublication.PublisherConfirms(complete!, passages, holder, siren, new(2, passages[1])));
        Assert.Null(ProfessionalPublication.CompleteDecision(Response("incomplete", line), anchored, passages, holder, 1));
        Assert.Null(ProfessionalPublication.CompleteDecision(Response("completed", line + "\n{"), anchored, passages, holder, 1));
        Assert.True(ProfessionalPublication.PublisherSiteMatches("https://cabinet.example", "https://cabinet.example/legal", "https://cabinet.example/equipe"));
        Assert.False(ProfessionalPublication.PublisherSiteMatches("https://cabinet.example", "https://cabinet.example:444/legal", "https://cabinet.example/equipe"));
        Assert.False(ProfessionalPublication.PublisherSiteMatches("https://cabinet.example", "https://autre.cabinet.example/legal", "https://cabinet.example/equipe"));
    }
    private sealed class Replies(params string[] answers) : HttpMessageHandler
    {
        private int index;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = LunaResponses.Model,
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = answers[index++] } } } },
                    usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0 }, output_tokens = 32 }
                }))
            });
    }
}
