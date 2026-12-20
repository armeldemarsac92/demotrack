using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ProfessionalPublicationRecoveryTests
{
    private const string Source = FranceInvestStudiesConnector.Source;
    private const string Url = "https://www.franceinvest.eu/etude.pdf";
    private const decimal ReadingCost = 0.000018m;

    [PostgreSqlFact]
    public Task ATemporarilyUnavailableFirstHolderDoesNotBlockTheSecond() => CheckRecoveryAsync(unavailable: 0);

    [PostgreSqlFact]
    public Task ATemporarilyUnavailableSecondHolderDoesNotBlockTheFirst() => CheckRecoveryAsync(unavailable: 1);

    [PostgreSqlFact]
    public Task CrashBeforeAdmissionKeepsTheCompletedAttributionAndNeverResubmitsAnUnknownRequest() =>
        CheckRecoveryAsync(unavailable: 1, crash: true);

    private static Task CheckRecoveryAsync(int unavailable, bool crash = false) => WithDatabase(async (dataSource, db) =>
    {
        Role[] roles =
        [
            new("Alix", "Exemple", "directrice", "Société Exemple", 1),
            new("Camille", "Robin", "président", "Atelier des Rivages", 2)
        ];
        var firstPublished = roles[1 - unavailable];
        var remaining = roles[unavailable];
        var passages = roles.Select(role => role.Text).ToArray();
        var digest = DocumentExtraction.Digest(string.Join('\n', passages));
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = Source + ":etude";
        config[grant + "Sha256"] = digest;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        var reply = new Reply(roles, remaining, crash);
        using var provider = new HttpClient(reply);
        var luna = new LunaResponses(provider, "test", "qualification", false);
        config[grant + "Destination"] = luna.Destination;
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == Source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var document = new SourceDocument("edition", "France Invest", "Études", "etude", Url,
            "Étude fictive", "2026-03-20T00:00:00Z", "2026-03-18", "etude.pdf", "Droits réservés", digest);
        var piece = new ProfessionalPublication.Piece(document, passages, roles.Select(role => role.Locator).ToArray(), []);
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, Source, piece, default));
        var projection = new IdentityProjection(dataSource);
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        async Task PublishPendingAsync()
        {
            await ProfessionalPublication.ResumeAsync(services, Source, default);
            foreach (var batch in await db.QueryAsync<(Guid Id, long Revision)>("""
                SELECT id, revision FROM ingestion.batch WHERE source = @Source ORDER BY revision
                """, new { Source }))
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.Id, Source, batch.Revision), default);
        }

        async Task<string[]> AssertVisibleRolesAsync(params Role[] expected)
        {
            var edges = (await db.QueryAsync<(long Id, string Title)>("""
                SELECT edge_id, title FROM read_model.graph_edge e WHERE source = @Source AND fact_kind = 'position'
                    AND read_model.ordinary_graph_edge_is_public(e) ORDER BY title
                """, new { Source })).ToArray();
            Assert.Equal(expected.Select(role => role.Title).Order(), edges.Select(edge => edge.Title).Order());
            var keys = new List<string>();
            foreach (var role in expected)
            {
                var edge = Assert.Single(edges, edge => edge.Title == role.Title);
                var evidence = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/edges/{edge.Id}/evidence");
                var proof = evidence.GetProperty("proof");
                Assert.Equal(digest, proof.GetProperty("documentSha256").GetString());
                Assert.Equal(Url, proof.GetProperty("documentUrl").GetString());
                Assert.Equal(role.Locator, proof.GetProperty("locator").GetString());
                keys.Add(proof.GetProperty("observationKey").GetString()!);
            }
            return keys.ToArray();
        }

        Task<decimal> SettledCostAsync() => db.ExecuteScalarAsync<decimal>(
            "SELECT coalesce(sum(settled_cost_usd), 0) FROM knowledge.document_analysis_attempt");
        Task MakeDueAsync() => db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
            WHERE kind IN ('document-admission', 'document-facts') AND next_attempt_at IS NOT NULL
            """);

        if (crash)
        {
            // Stop between the independent submissions and the first publication transaction.
            var extraction = services.GetRequiredService<DocumentExtraction>();
            var id = await db.QuerySingleAsync<long>("SELECT id FROM ingestion.available_document_reading");
            var approval = (await ProfessionalPublicationRepository.ApprovalAsync(db, id, default))!;
            var normalization = await extraction.ReadAsync(approval, () => true, default, requireCurrentEdition: false);
            Assert.Equal("normalized", await DocumentExtraction.ReconcileAsync(db, approval, normalization.Request!, default));
            const string purpose = "affiliation-professionnelle";
            Assert.Equal("verified", (await extraction.ReviewAsync(approval, purpose,
                firstPublished.Holder, firstPublished.Passage, () => true, default)).Outcome);
            await Assert.ThrowsAsync<HttpRequestException>(() => extraction.ReviewAsync(approval, purpose,
                remaining.Holder, remaining.Passage, () => true, default));
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET lease_expires_at = statement_timestamp()
                WHERE kind = 'document-facts' AND lease_token IS NOT NULL
                """));
        }
        await PublishPendingAsync();
        var initialKey = Assert.Single(await AssertVisibleRolesAsync(firstPublished));
        Assert.Equal(4, reply.Calls);
        Assert.Equal(3 * ReadingCost, await SettledCostAsync());
        Assert.True(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM knowledge.enrichment_request WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL)
            """));
        reply.Available = true;
        await MakeDueAsync();
        var stale = Assert.Single(await ProfessionalPublicationRepository.ResumeDueAsync(db, Source,
            config.GetSection(ProfessionalPublication.Authorizations).GetChildren().ToArray(), default));
        await PublishPendingAsync();
        if (crash)
        {
            await AssertVisibleRolesAsync(firstPublished);
            Assert.Equal(4, reply.Calls);
            Assert.Equal(3 * ReadingCost, await SettledCostAsync());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE status IN ('submission_started','outcome_unknown') AND reserved_cost_usd > 0
                """));
            return;
        }
        await AssertVisibleRolesAsync(firstPublished, remaining);
        Assert.Equal(5, reply.Calls);
        Assert.Equal(4 * ReadingCost, await SettledCostAsync());
        Assert.Null(await ProfessionalPublication.ResumeAsync(services, Source, default));

        // A second executor can have selected the admission before the first completed it.
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE kind = 'document-admission'
            """);
        await using (var tx = await db.BeginTransactionAsync())
            Assert.False(await new ProfessionalPublicationRepository(db, tx).IsCurrentAsync(stale, default));
        await PublishPendingAsync();
        await AssertVisibleRolesAsync(firstPublished, remaining);
        Assert.Equal(5, reply.Calls);
        Assert.Equal(4 * ReadingCost, await SettledCostAsync());

        await new SnapshotStore(dataSource).WithdrawAsync(Source, "observation", initialKey, default);
        await AssertVisibleRolesAsync(remaining);
        await projection.RebuildAsync(Source, default);
        await AssertVisibleRolesAsync(remaining);
        Assert.Equal(5, reply.Calls);
        Assert.Equal(4 * ReadingCost, await SettledCostAsync());
    });

    private sealed record Role(string GivenName, string FamilyName, string Title, string Organization, int Passage)
    {
        public string Holder => $"{GivenName} {FamilyName}";
        public string Text => $"{Holder}, {Title} de {Organization}.";
        public string Locator => $"Paragraphe {Passage}";
    }

    private sealed class Reply(Role[] roles, Role unavailable, bool crash) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Available { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
            var input = JsonElement.Parse(body.GetProperty("input").GetString()!);
            string text;
            if (input.ValueKind == JsonValueKind.Array)
            {
                text = input[0].TryGetProperty("n", out _)
                    ? string.Join('\n', roles.Select(role => JsonSerializer.Serialize(new NormalizedFact(role.Passage, "exercice", "affirme",
                        role.Holder, role.Title, role.Organization), JsonSerializerOptions.Web)))
                    : string.Join('\n', roles.Select(role => JsonSerializer.Serialize(new RawFact("attribution", [new(role.Passage, role.Text)]))));
            }
            else
            {
                var question = input.GetProperty("proposition");
                var role = roles.Single(role => role.Holder == question.GetProperty("titulaire").GetString());
                Assert.Equal(role.Passage, question.GetProperty("passage").GetInt32());
                if (role == unavailable && !Available)
                    // This request alone is refused. A 429 defers the entire provider.
                    return new HttpResponseMessage(crash ? HttpStatusCode.InternalServerError : HttpStatusCode.Forbidden);
                text = JsonSerializer.Serialize(new DecisionReview(role.Holder, "confirmed", [new(role.Passage, role.Text)], role.Passage,
                    Objet: role.Title, Portee: role.Organization, Prenom: role.GivenName, Nom: role.FamilyName), JsonSerializerOptions.Web);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    model = LunaResponses.Model,
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text } } } },
                    usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
                })
            };
        }
    }
}
