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

public sealed class ProfessionalPublicationRevisionTests
{
    private const string Source = FranceInvestStudiesConnector.Source;
    private const string Holder = "Camille Robin";
    private const string Original = "Camille Robin, directrice de Atelier des Rivages.";
    private const string Disputed = "Mention à vérifier. " + Original;
    private const string Revised = "Rectificatif. La mention de Atelier des Rivages est erronée. Camille Robin, directrice de Société Exemple.";

    [PostgreSqlFact]
    public Task CorrectionRetiresTheOldEmployerAndKeepsItsEvidence() => CheckCorrectionAsync(false);

    [PostgreSqlFact]
    public Task LateDeliveryOfOriginalDoesNotRestoreTheWrongEmployer() => CheckCorrectionAsync(true);

    [PostgreSqlFact]
    public Task CorrectionWaitsForAnUnresolvedTargetWithoutAnAdmissionReceipt() =>
        CheckCorrectionAsync(false, PendingTarget.Abstention);

    [PostgreSqlFact]
    public Task WithdrawingTheUnresolvedEditionReopensTheSurvivingCorrection() =>
        CheckCorrectionAsync(false, PendingTarget.Withdrawal);

    private enum PendingTarget { None, Abstention, Withdrawal }

    private static Task CheckCorrectionAsync(bool reversed, PendingTarget pending = PendingTarget.None) => WithDatabase(async (dataSource, db) =>
    {
        var delayedTarget = pending != PendingTarget.None;
        await DatedMandateTests.PublishCareerPlanAsync(dataSource, db);
        await new SnapshotStore(dataSource).WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        string[] editions = delayedTarget ? [Original, Disputed, Revised] : reversed ? [Revised, Original] : [Original, Revised];
        List<string?> answers = [];
        foreach (var edition in editions)
        {
            answers.AddRange(Reading(edition));
            if (edition == Disputed)
                answers[^1] = null;
        }
        if (pending == PendingTarget.Abstention)
            answers.Add(JsonSerializer.Serialize(new DecisionReview(Holder, "unknown", [], 1), JsonSerializerOptions.Web));
        var correction = new PositionRelationJudgment(1, 1, Holder, true, "rectification", ["organisme"],
            "Rectificatif", "Atelier des Rivages", null, "Société Exemple", null, null, null, null, [new(1, Revised)], [new(1, Original)]);
        var undecided = new PositionRelationJudgment(1, null, Holder, false, "incertitude", [],
            null, null, null, null, null, null, null, null, [], []);
        foreach (var edition in new[] { Original, Revised }.OrderBy(DocumentExtraction.Digest, StringComparer.Ordinal))
        {
            var answer = JsonSerializer.Serialize(edition == Revised ? correction : undecided, JsonSerializerOptions.Web);
            answers.AddRange([answer, answer]);
        }
        var reply = new ProfessionalPublicationTests.Reply([.. answers]);
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == Source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var projection = new IdentityProjection(dataSource);
        const string career = "SELECT count(*) FROM read_model.career_identity";
        foreach (var text in editions)
        {
            var digest = DocumentExtraction.Digest(text);
            var grant = ProfessionalPublication.Authorizations + $":{Array.IndexOf(editions, text)}:";
            config[grant + "Id"] = Source + ":etude";
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "Destination"] = luna.Destination;
            var document = new SourceDocument("edition", "France Invest", "Études", "etude",
                "https://www.franceinvest.eu/etude.pdf#page=1", "Étude", "2026-03-20T00:00:00Z", "2026-03-18", "étude.pdf", "Test", digest);
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, Source, new(document, [text], ["Page 1"], []), default));
            var admitted = await ProfessionalPublication.ResumeAsync(services, Source, default);
            if (text == Disputed)
            {
                Assert.Equal("evidence-pending", admitted?.Outcome);
                continue;
            }
            Assert.Equal("accepted", admitted?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(admitted!.BatchId!.Value, Source, admitted.Revision), default);
            if (text == editions[0])
                Assert.Equal(reversed ? 0 : 2, await db.ExecuteScalarAsync<int>(career));
        }
        if (delayedTarget)
        {
            Assert.Equal(9, reply.Calls);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            if (pending == PendingTarget.Withdrawal)
                await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", DocumentExtraction.Digest(Disputed), default);
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind IN ('document-admission', 'document-facts') AND next_attempt_at IS NOT NULL
                """);
            await ProfessionalPublication.ResumeAsync(services, Source, default);
        }
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(career));
        const string visible = "SELECT count(*) FROM read_model.graph_edge WHERE source = @Source AND fact_kind = 'position'";
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(visible, new { Source }));
        Assert.Null(await ProfessionalPublication.ResumeAsync(services, Source, default));
        await projection.RebuildAsync(Source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(visible, new { Source }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(career));
        Assert.Equal(DocumentExtraction.Digest(Original), await db.QuerySingleAsync<string>("""
            SELECT read_model.position_revision_evidence(observation_id) #>> '{0,sha256}'
            FROM read_model.position WHERE source = @Source
            """, new { Source }));
        Assert.Equal(pending switch { PendingTarget.Abstention => 14, PendingTarget.Withdrawal => 13, _ => 10 }, reply.Calls);
    });

    private static string[] Reading(string text)
    {
        var organization = text == Revised ? "Société Exemple" : "Atelier des Rivages";
        return [
            JsonSerializer.Serialize(new RawFact("attribution", [new(1, text)])),
            JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", Holder, "directrice", organization), JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new DecisionReview(Holder, "confirmed", [new(1, text)], 1,
                Objet: "directrice", Portee: organization, Prenom: "Camille", Nom: "Robin"), JsonSerializerOptions.Web)
        ];
    }
}
