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

    [PostgreSqlFact]
    public Task AnUnreadEditionBlocksOnlyTheCorrectionUntilItAbstains() =>
        CheckCorrectionAsync(true, PendingTarget.UnreadAbstention);

    [PostgreSqlFact]
    public Task AWithdrawnUnreadEditionReleasesTheCorrection() =>
        CheckCorrectionAsync(false, PendingTarget.UnreadWithdrawal);

    [PostgreSqlFact]
    public Task ADelayedReadingWithAnotherTargetPreventsAnArbitraryCorrection() =>
        CheckCorrectionAsync(false, PendingTarget.Competition);

    [PostgreSqlFact]
    public Task AThirdEditionReopensTheDecisionAndItsWithdrawalReusesTheFirstComparison() =>
        CheckCorrectionAsync(true, PendingTarget.LateCompetition);

    private enum PendingTarget { None, Abstention, Withdrawal, UnreadAbstention, UnreadWithdrawal, Competition, LateCompetition }

    private static Task CheckCorrectionAsync(bool reversed, PendingTarget pending = PendingTarget.None) => WithDatabase(async (dataSource, db) =>
    {
        var delayedTarget = pending is not (PendingTarget.None or PendingTarget.LateCompetition);
        var unread = pending is PendingTarget.UnreadAbstention or PendingTarget.UnreadWithdrawal or PendingTarget.Competition;
        var competing = pending is PendingTarget.Competition or PendingTarget.LateCompetition;
        await DatedMandateTests.PublishCareerPlanAsync(dataSource, db);
        await new SnapshotStore(dataSource).WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        string[] editions = delayedTarget ? [Original, Disputed, Revised] : [Original, Revised];
        if (reversed)
            Array.Reverse(editions);
        if (pending == PendingTarget.LateCompetition)
            editions = [.. editions, Disputed];
        List<string?> answers = [];
        foreach (var edition in editions)
        {
            if (edition == Disputed && (competing || unread))
                continue;
            answers.AddRange(Reading(edition));
            if (edition == Disputed)
                answers[^1] = null;
        }
        if (pending == PendingTarget.LateCompetition)
            answers.AddRange(ComparisonAnswers([Original, Revised]));
        if (competing)
            answers.AddRange(Reading(Disputed));
        if (pending == PendingTarget.UnreadAbstention)
            answers.AddRange(Reading(Disputed).Take(2));
        if (pending is PendingTarget.Abstention or PendingTarget.UnreadAbstention)
            answers.Add(JsonSerializer.Serialize(new DecisionReview(Holder, "unknown", [], 1), JsonSerializerOptions.Web));
        answers.AddRange(ComparisonAnswers(competing ? editions : [Original, Revised]));
        if (pending == PendingTarget.Competition)
            answers.AddRange(ComparisonAnswers([Original, Revised]));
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
            if (text == Disputed && unread)
            {
                Assert.Equal(1, await db.ExecuteAsync("""
                    UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() + interval '1 hour'
                    WHERE kind = 'document-admission' AND input_revision = (SELECT id FROM ingestion.document WHERE sha256 = @digest)
                    """, new { digest }));
                continue;
            }
            var admitted = await ProfessionalPublication.ResumeAsync(services, Source, default);
            if (text == Disputed && delayedTarget)
            {
                Assert.Equal("evidence-pending", admitted?.Outcome);
                continue;
            }
            Assert.Equal("accepted", admitted?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(admitted!.BatchId!.Value, Source, admitted.Revision), default);
            if (text == editions[0])
                Assert.Equal(reversed ? 0 : 2, await db.ExecuteScalarAsync<int>(career));
            if (text == Original && pending == PendingTarget.LateCompetition)
                Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
        }
        if (delayedTarget)
        {
            Assert.Equal(unread ? 6 : 9, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(career));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            if (pending is PendingTarget.Withdrawal or PendingTarget.UnreadWithdrawal)
                await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", DocumentExtraction.Digest(Disputed), default);
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind IN ('document-admission', 'document-facts') AND next_attempt_at IS NOT NULL
                """);
            var resumed = await ProfessionalPublication.ResumeAsync(services, Source, default);
            if (competing)
            {
                Assert.Equal("accepted", resumed?.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(resumed!.BatchId!.Value, Source, resumed.Revision), default);
            }
        }
        const string visible = "SELECT count(*) FROM read_model.graph_edge WHERE source = @Source AND fact_kind = 'position'";
        Assert.Equal(competing ? 3 : 1, await db.ExecuteScalarAsync<int>(visible, new { Source }));
        Assert.Null(await ProfessionalPublication.ResumeAsync(services, Source, default));
        await projection.RebuildAsync(Source, default);
        Assert.Equal(competing ? 3 : 1, await db.ExecuteScalarAsync<int>(visible, new { Source }));
        if (competing)
        {
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            Assert.Equal(pending == PendingTarget.LateCompetition ? 19 : 15, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.position_relation WHERE reason = 'cible concurrente'
                """));
            await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", DocumentExtraction.Digest(Disputed), default);
            await ProfessionalPublication.ResumeAsync(services, Source, default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            await projection.RebuildAsync(Source, default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(visible, new { Source }));
        }
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(career));
        Assert.Equal(DocumentExtraction.Digest(Original), await db.QuerySingleAsync<string>("""
            SELECT read_model.position_revision_evidence(observation_id) #>> '{0,sha256}'
            FROM read_model.position WHERE source = @Source
            """, new { Source }));
        Assert.Equal(pending switch
        {
            PendingTarget.Abstention => 14,
            PendingTarget.Withdrawal or PendingTarget.UnreadAbstention => 13,
            PendingTarget.Competition or PendingTarget.LateCompetition => 19,
            _ => 10
        }, reply.Calls);
    });

    private static IEnumerable<string> ComparisonAnswers(string[] editions)
    {
        var ordered = editions.OrderBy(DocumentExtraction.Digest, StringComparer.Ordinal).ToArray();
        foreach (var edition in ordered)
        {
            var answer = string.Join('\n', ordered.Where(other => other != edition).Select((prior, index) =>
                JsonSerializer.Serialize(edition == Revised
                    ? new PositionRelationJudgment(index + 1, 1, Holder, true, "rectification", ["organisme"],
                        "Rectificatif", "Atelier des Rivages", null, "Société Exemple", null, null, null, null,
                        [new(1, Revised)], [new(1, prior)])
                    : new PositionRelationJudgment(index + 1, null, Holder, false, "incertitude", [],
                        null, null, null, null, null, null, null, null, [], []), JsonSerializerOptions.Web)));
            yield return answer;
            yield return answer;
        }
    }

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
