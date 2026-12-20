using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class BiographyReadingSafeguardsTests
{
    private static readonly DateTimeOffset Acquired = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Source = BercyBiographyConnector.Source;
    private const string Holder = "Camille Exemple";
    private const string Organization = "Conseil fictif";
    private const string Title = "directrice";
    private static readonly CitedDate Effective = new("1 janvier 2027", "2027-01-01");

    [Fact]
    public void ContradictoryWitnessesForTheSameOccurrencePreventCorroboration()
    {
        const string otherOrganization = "Comité fictif";
        const string passage = "Camille Exemple est nommée directrice du Conseil fictif ou du Comité fictif à compter du 1 janvier 2027.";
        var citation = new RawCitation(2, passage);
        var input = new BiographyNoticeInput("example", new string('a', 64), Holder, "RSS", [0, 1], null,
            [Holder, passage], "grant", "destination", new("Institution fictive", "Licence ouverte"), [], new string('a', 64));
        var proposal = Assert.Single(BiographyPositionVerification.Proposals(input,
            [new(1, "nomination", "affirme", Holder, Title, Organization, Date: Effective)],
            [new(passage, [citation])], BiographyNotices.Bercy.Contract));
        PositionReview accepted = new(Title, Organization, Effective, null, true, true, [citation], 1, Holder, "nomination");
        Assert.Single(BiographyPositionVerification.Verify(input, [proposal], [accepted]));
        Assert.Empty(BiographyPositionVerification.Verify(input, [proposal],
            [accepted, accepted with { Organisme = otherOrganization }]));
        Assert.Empty(BiographyPositionVerification.Verify(input, [proposal], [accepted, accepted with { Affirmee = false }]));
    }

    [PostgreSqlFact]
    public Task ScheduledAppointmentsRequireCurrentPublicationRightsAtTheirEffectiveDate() => WithDatabase(async (database, db) =>
    {
        var settings = new ConfigurationManager();
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var notices = new[] { Notice("appointment-a", Holder, 'a'), Notice("appointment-b", "Morgan Exemple", 'b') };
        for (var i = 0; i < notices.Length; i++)
        {
            var chapter = Chapter(i);
            settings[chapter + "Id"] = Source + ":" + notices[i].Id;
            settings[chapter + "Sha256"] = notices[i].Document.Sha256;
            settings[chapter + "Destination"] = DocumentExtraction.Digest("Global:qualification");
            settings[chapter + "Reference"] = "synthetic-grant-" + i;
            settings[chapter + "MayPublish"] = "true";
            settings[chapter + "Passages:0"] = "1";
        }
        var clock = new CollectionClock(Acquired);
        var reader = new DocumentExtraction(database, null);
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy,
            notices, [], notices.Length, new string('c', 64), Acquired, default)).Outcome);
        using var provider = new HttpClient(new Replies(notices.SelectMany(AppointmentReplies)));
        var published = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy,
            new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default, clock: clock);
        Assert.Equal("accepted", published?.Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation WHERE temporal_status = 'planned'"));
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(published!.BatchId!.Value, Source, published.Revision), default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(Effective.Valeur, await db.ExecuteScalarAsync<string>("SELECT next_publication::text FROM ingestion.biography_capture"));
        Assert.Null(await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, reader, default, clock: clock));

        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_attempt WHERE contract_version = 'verified-positions-v1'
              AND prompt_version = '3' AND conversion_generation = 6
            """));
        foreach (var request in await db.QueryAsync<string>("SELECT request_json FROM knowledge.document_analysis_attempt WHERE contract_version = 'verified-positions-v1'"))
        {
            using var envelope = JsonDocument.Parse(request);
            using var payload = JsonDocument.Parse(envelope.RootElement.GetProperty("input").GetString()!);
            Assert.All(payload.RootElement.GetProperty("fonctions").EnumerateArray(), question =>
            {
                Assert.False(question.TryGetProperty("titulaire", out _));
                Assert.False(question.TryGetProperty("nature", out _));
                Assert.False(question.TryGetProperty("organisme", out _));
                Assert.False(question.TryGetProperty("debut", out _));
                Assert.False(question.TryGetProperty("fin", out _));
            });
        }

        // A retained historical observation may have marked a planned role as public.
        // It must keep its planned status if the other notice advances alone.
        await db.ExecuteAsync("""
            UPDATE ingestion.observation o SET visibility = 'public'
            FROM ingestion.position_observation p WHERE o.id = p.observation_id AND p.person_key = 'biographies:person:appointment-a'
            """);
        settings[Chapter(0) + "MayPublish"] = "false";
        settings[Chapter(1) + "MayPublish"] = "false";
        clock.Now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.Null(await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, reader, default, clock: clock));
        Assert.Empty(await db.QueryAsync<string>("SELECT title FROM ingestion.position_observation WHERE temporal_status <> 'planned'"));

        settings[Chapter(1) + "MayPublish"] = "true";
        var sibling = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, reader, default, clock: clock);
        Assert.Equal("accepted", sibling?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(sibling!.BatchId!.Value, Source, sibling.Revision), default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(["biographies:person:appointment-b"], await db.QueryAsync<string>("""
            SELECT person_key FROM ingestion.position_observation WHERE temporal_status <> 'planned' ORDER BY person_key
            """));
        settings[Chapter(0) + "MayPublish"] = "true";
        var activated = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, reader, default, clock: clock);
        Assert.Equal("accepted", activated?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(activated!.BatchId!.Value, Source, activated.Revision), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.position_observation WHERE temporal_status <> 'planned'
              AND batch_id = (SELECT id FROM ingestion.batch WHERE source = @source ORDER BY revision DESC LIMIT 1)
            """, new { source = Source }));
        Assert.Equal(6, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
    });

    private static string Chapter(int index) => BiographyCapture.Authorizations + $":{index}:";

    private static BiographyCaptureNotice Notice(string id, string holder, char digest)
    {
        var hash = new string(digest, 64);
        var title = "Nomination de " + holder;
        var document = new SourceDocument(id + ":" + hash, "Institution fictive", "Communiqués", id,
            $"https://presse.economie.gouv.fr/{id}/", title, Acquired.ToString("O"), "2026-12-01", "", "Licence ouverte", hash);
        return new(id, document, null, null, "RSS", [title, $"{holder} est nommée {Title} du {Organization} à compter du {Effective.Texte}."], [0, 1]);
    }

    private static string[] AppointmentReplies(BiographyCaptureNotice notice)
    {
        var holder = notice.Passages[0]["Nomination de ".Length..];
        var passage = notice.Passages[1];
        var evidence = new[] { new { passage = 2, citation = passage } };
        var date = new { texte = Effective.Texte, valeur = Effective.Valeur };
        return [
            JsonSerializer.Serialize(new { fait = passage, preuves = evidence }),
            JsonSerializer.Serialize(new { n = 1, nature = "nomination", modalite = "affirme", titulaire = holder, fonction = Title, organisme = Organization, date }),
            JsonSerializer.Serialize(new { n = 1, titulaire = holder, nature = "nomination", fonction = Title, organisme = Organization, debut = date,
                fin = (object?)null, affirmee = true, seule = true, preuves = evidence })
        ];
    }

    private sealed class CollectionClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Replies(IEnumerable<string> answers) : HttpMessageHandler
    {
        private readonly Queue<string> replies = new(answers);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = LunaResponses.Model,
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = replies.Dequeue() } } } },
                    usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
                }))
            });
    }
}
