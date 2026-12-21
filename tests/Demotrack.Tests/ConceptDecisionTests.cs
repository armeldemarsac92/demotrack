using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class ConceptDecisionTests
{
    private static readonly ConceptDecisionPair Pair = new(new("Archiviste", "Classement de fonds"),
        new("Responsable des archives", "Classement de fonds"));

    [Fact]
    public async Task LesDescriptionsSontSymetriquesEtLeContratEstBorne()
    {
        var (_, key) = ConceptDecisionStore.Normalize(Pair);
        Assert.Equal(key, ConceptDecisionStore.Normalize(new(Pair.Right, Pair.Left)).Key);
        Assert.NotEqual(key, ConceptDecisionStore.Normalize(Pair with { Right = Pair.Right with { Scope = "Gestion du budget" } }).Key);
        Assert.Throws<InvalidDataException>(() => ConceptDecisionStore.Normalize(new(Pair.Left, Pair.Left)));
        Assert.Throws<InvalidDataException>(() => ConceptDecisionStore.Normalize(Pair with { Left = new(new string('x', 8192), "Classement") }));
        const string extra = """{"left":{"label":"Archiviste","scope":"Classement","extra":"identifiant"},"right":{"label":"Documentaliste","scope":"Documentation"}}""";
        await Assert.ThrowsAsync<JsonException>(() => ConceptDecisionEnrichment.ReadPairAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(extra)), CancellationToken.None));
    }

    [Fact]
    public void LeRejeuDuPredicatHistoriqueVerifieLaQuestionEtLaReponse()
    {
        var key = ConceptDecisionStore.Key(Pair, ArchivedConceptJudgment.ContractVersion, ArchivedConceptJudgment.PromptVersion);
        const string request = """
            {
              "model":"gpt-6-luna",
              "input":[{"content":[{"type":"input_json","data":{
                "left":{"label":"Archiviste","scope":"Classement de fonds"},
                "right":{"label":"Responsable des archives","scope":"Classement de fonds"}
              }}]}],
              "questions":[{"type":"predicate","name":"same_professional_concept"}]
            }
            """;
        const string response = """
            {"model":"gpt-6-luna","answers":[{"name":"same_professional_concept","type":"predicate","probability":0.95}]}
            """;
        var archive = new ArchivedConceptJudgment(Pair.Left.Label, Pair.Left.Scope, Pair.Right.Label, Pair.Right.Scope,
            request, DocumentExtraction.Digest(request), response, 0.95m, false);

        Assert.True(archive.Matches(key));
        Assert.False(archive.Matches(ConceptDecisionStore.Normalize(Pair).Key));
        Assert.False((archive with { RightScope = "Gestion du budget" }).Matches(key));
        Assert.False((archive with { Probability = 0.05m }).Matches(key));
        Assert.False((archive with { Response = "{}" }).Matches(key));
    }

    [PostgreSqlTest.PostgreSqlFact]
    public Task QualificationPriveeBudgetReemploiEtTentativeInconnue() => PostgreSqlTest.WithDatabase(async (dataSource, db) =>
    {
        const string section = "Canonical:ConceptDecisions:";
        var token = CancellationToken.None;
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [section + "Database"] = "demotrack_qualification_other",
            [section + "ProjectId"] = "proj_qualification_test",
            [section + "Region"] = "Global",
            [section + "Anonymized"] = "true",
            ["OPENAI_API_KEY"] = "test"
        }).Build();
        using var provider = new Provider();
        var enrichment = new ConceptDecisionEnrichment(dataSource, settings, provider);
        Assert.False(enrichment.CanQualify);
        await Assert.ThrowsAsync<InvalidDataException>(() => enrichment.QueueAsync(Pair, token));
        settings[section + "Database"] = db.Database;
        settings[section + "ProjectId"] = "invalid";
        Assert.False(enrichment.CanQualify);
        settings[section + "ProjectId"] = "proj_qualification_test";
        settings[section + "Anonymized"] = "false";
        Assert.False(enrichment.CanQualify);
        settings[section + "Anonymized"] = "true";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "proj_qualification_test";
        Assert.False(enrichment.CanQualify);
        settings["Canonical:DocumentAnalysis:ProjectId"] = null;
        Assert.True(enrichment.CanQualify);
        var job = EnrichmentCatalog.Find(ConceptDecisionStore.Kind);
        Assert.NotNull(job);
        Assert.DoesNotContain(job, EnrichmentCatalog.Scheduled(settings));
        settings[section + "Enabled"] = "true";
        Assert.Contains(job, EnrichmentCatalog.Scheduled(settings));

        var first = await enrichment.QueueAsync(Pair, token);
        Assert.Equal(first, await enrichment.QueueAsync(new(Pair.Right, Pair.Left), token));
        Assert.Equal("concept-authorization-pending", await enrichment.RunAsync(token));
        Assert.Equal(0, provider.Calls);
        Approve(0, first);
        await enrichment.QueueAsync(Pair, token);
        Assert.Equal("concept-authorization-pending", await enrichment.RunAsync(token));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        settings[section + "Approvals:0:MayUpload"] = "true";
        settings["Sync:Enabled"] = "false";
        await enrichment.QueueAsync(Pair, token);
        Assert.Equal("openai-access-pending", await enrichment.RunAsync(token));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        settings["Sync:Enabled"] = "true";
        await enrichment.QueueAsync(Pair, token);
        Assert.Equal("openai-batch", await enrichment.RunAsync(token));
        Assert.Equal(1, provider.RemainingFiles);
        Assert.Equal(0, provider.Calls);
        // Losing the deposit right between upload and creation must release the line.
        settings[section + "Approvals:0:MayUpload"] = "false";
        await Advance();
        await Advance();
        Assert.Equal(0, provider.RemainingFiles);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0m, await db.ExecuteScalarAsync<decimal>("SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));

        settings[section + "Approvals:0:MayUpload"] = "true";
        await enrichment.QueueAsync(Pair, token);
        Assert.Equal("openai-batch", await enrichment.RunAsync(token));
        Assert.Equal("openai-batch", await Advance());
        Assert.Equal(1, provider.Calls);
        Assert.True(await db.ExecuteScalarAsync<decimal>("SELECT reserved_usd FROM knowledge.document_analysis_daily_budget") > 0);
        await Advance();
        Assert.Equal("concept-equivalent", await Advance());
        Assert.Equal(0, provider.RemainingFiles);
        var result = await db.QuerySingleAsync<(Guid Id, decimal Score)>("""
            SELECT result_attempt_id, probability FROM knowledge.concept_decision_question WHERE reuse_key = @first
            """, new { first });
        Assert.Equal(0.95m, result.Score);
        Assert.True(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM knowledge.analysis_question_authorization p
              JOIN knowledge.document_analysis_attempt a ON a.id = p.attempt_id
              JOIN knowledge.document_analysis_remote_batch b ON b.id = a.remote_batch_id
              WHERE p.attempt_id = @Id AND p.destination = b.project_id AND b.phase = 'done')
            """, new { result.Id }));
        Assert.Equal(0.000009m, await db.ExecuteScalarAsync<decimal>("SELECT settled_usd FROM knowledge.document_analysis_daily_budget"));

        settings["OPENAI_API_KEY"] = null;
        settings[section + "Approvals:0:MayUpload"] = "false";
        Assert.Equal(first, await enrichment.QueueAsync(new(Pair.Right, Pair.Left), token));
        Assert.Equal("idle", await enrichment.RunAsync(token));
        Assert.Equal("concept-equivalent", await db.ExecuteScalarAsync<string>("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
            WHERE kind = 'concept-decisions' AND request_key = @first AND next_attempt_at IS NULL
            RETURNING outcome
            """, new { first }));
        settings[section + "ProjectId"] = "proj_other_qualification_test";
        settings[section + "Approvals:0:Destination"] = DocumentExtraction.Digest("Global:proj_other_qualification_test");
        Assert.Equal("concept-authorization-pending", await enrichment.RunAsync(token));
        settings[section + "ProjectId"] = "proj_qualification_test";
        Approve(0, first);
        await enrichment.QueueAsync(Pair, token);
        Assert.Equal("concept-equivalent", await enrichment.RunAsync(token));
        Assert.Equal(1, provider.Calls);
        Assert.Equal(result.Id, await db.ExecuteScalarAsync<Guid>("SELECT result_attempt_id FROM knowledge.concept_decision_question WHERE reuse_key = @first", new { first }));

        settings["OPENAI_API_KEY"] = "test";
        var secondPair = Pair with { Left = Pair.Left with { Scope = "Numérisation des catalogues" } };
        var second = await enrichment.QueueAsync(secondPair, token);
        Approve(1, second);
        settings[section + "Approvals:1:MayUpload"] = "true";
        Assert.Equal("openai-batch", await enrichment.RunAsync(token));
        await Advance();
        // An unknown outcome is reconciled with the file of the same submitted batch.
        var unknown = await db.QuerySingleAsync<Guid>("""
            UPDATE knowledge.document_analysis_attempt SET status = 'outcome_unknown'
            WHERE origin_request_key = @second AND remote_batch_id IS NOT NULL RETURNING id
            """, new { second });
        await enrichment.QueueAsync(secondPair, token);
        Assert.Equal("openai-outcome-unknown", await Advance());
        Assert.Equal("concept-indeterminate", await Advance());
        Assert.Equal(unknown, await db.ExecuteScalarAsync<Guid>("SELECT result_attempt_id FROM knowledge.concept_decision_question WHERE reuse_key = @second", new { second }));
        Assert.Equal(0m, await db.ExecuteScalarAsync<decimal>("SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));
        Assert.Equal(2, provider.Calls);

        await db.ExecuteAsync("UPDATE knowledge.document_analysis_daily_budget SET settled_usd = 10");
        var third = await enrichment.QueueAsync(Pair with { Right = Pair.Right with { Scope = "Direction des équipes" } }, token);
        Approve(2, third);
        settings[section + "Approvals:2:MayUpload"] = "true";
        Assert.Equal(OpenAiBudget.DeferredOutcome, await enrichment.RunAsync(token));
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));

        async Task<string> Advance()
        {
            await db.ExecuteAsync("UPDATE knowledge.document_analysis_remote_batch SET next_check_at = clock_timestamp() WHERE phase <> 'done'");
            return await enrichment.RunAsync(token);
        }

        void Approve(int index, string reuseKey)
        {
            settings[$"{section}Approvals:{index}:ReuseKey"] = reuseKey;
            settings[$"{section}Approvals:{index}:Destination"] = DocumentExtraction.Digest("Global:proj_qualification_test");
            settings[$"{section}Approvals:{index}:Reference"] = "qualification-test";
        }
    });

    private sealed class Provider() : BatchReplies("""{"probability":0.95}""", """{"probability":0.50}"""), IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(nameof(LunaResponses), name);
            return new(this, disposeHandler: false);
        }
    }
}
