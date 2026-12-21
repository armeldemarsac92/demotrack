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
    private const string Independent = "Luc Martin, comptable de Société Exemple.";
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

    [PostgreSqlFact]
    public Task TwoReadingsOmittingTheOriginalKeepTheCorrectionPending() => CheckOmittedCandidateAsync(FollowUp.Withdraw);

    [PostgreSqlFact]
    public Task TwoAbstentionsOnTheOriginalKeepItsProofWithoutAnotherRetry() => CheckOmittedCandidateAsync(FollowUp.Abstain);

    [PostgreSqlFact]
    public Task TwoReadingsOmittingAnotherTargetRequireTwoExplicitCompetitors() => CheckOmittedCandidateAsync(FollowUp.Compete);

    [PostgreSqlFact]
    public Task OneReadingOmittingAnotherTargetOnlyNeedsOneAnswerToRestoreTheCorrection() => CheckOmittedCandidateAsync(FollowUp.Exclude);

    [PostgreSqlFact]
    public Task AOneSidedObjectionDoesNotRetireTheOriginalDecision() => CheckOmittedCandidateAsync(FollowUp.Object);

    [PostgreSqlFact]
    public Task AnInvalidCitationIsNotAnotherMissingAnswer() => CheckOmittedCandidateAsync(FollowUp.InvalidProof);

    [PostgreSqlFact]
    public Task ASupplementOnAnotherCandidateStopsAutomaticRetries() => CheckOmittedCandidateAsync(FollowUp.Unanswered);

    private enum FollowUp { Withdraw, Abstain, Compete, Exclude, Object, InvalidProof, Unanswered }

    private static Task CheckOmittedCandidateAsync(FollowUp next) => WithDatabase(async (dataSource, db) =>
    {
        var omitted = next is FollowUp.Withdraw or FollowUp.Abstain ? Original : Disputed;
        var both = next is FollowUp.Withdraw or FollowUp.Abstain or FollowUp.Compete;
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        string[] editions = [Original, Revised, Disputed];
        var target = editions.Where(e => e != Revised).OrderBy(DocumentExtraction.Digest, StringComparer.Ordinal)
            .Select((prior, index) => (prior, number: index + 1)).Single(e => e.prior == omitted);
        var supplement = Judgment(Revised, next == FollowUp.InvalidProof ? "Citation absente du texte" : omitted,
            target.number, next is FollowUp.Compete or FollowUp.Object or FollowUp.InvalidProof);
        if (next == FollowUp.Unanswered)
            supplement = Judgment(Revised, Original, target.number == 1 ? 2 : 1, true);
        var reply = new BatchReplies(body =>
        {
            var input = JsonElement.Parse(body.GetProperty("input").GetString()!);
            if (input.ValueKind == JsonValueKind.Array || !input.TryGetProperty("candidats", out _))
                return ReadingAnswer(input);
            var comparison = input.Deserialize<PositionRelationContext>(JsonSerializerOptions.Web)!;
            if (comparison.ACompleter is not null)
            {
                Assert.NotEqual(FollowUp.Withdraw, next);
                return supplement;
            }
            var first = body.GetProperty("instructions").GetString() == PositionRelation.Question(false, true).Text;
            var skip = comparison.Passages[0] == Revised && comparison.Candidats.Length == 2 && (both || first)
                ? omitted : null;
            return ComparisonAnswer(comparison, skip, originalOnly: true);
        });
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == Source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var projection = new IdentityProjection(dataSource);
        async Task Admit(string edition)
        {
            await CaptureEditionAsync(services, config, luna, edition, Array.IndexOf(editions, edition), edition == Disputed);
            var admitted = await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
            Assert.Equal("accepted", admitted?.Outcome);
            foreach (var batch in await db.QueryAsync<(Guid Id, long Revision)>("""
                SELECT id, revision FROM ingestion.batch WHERE source = @Source ORDER BY revision
                """, new { Source }))
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.Id, Source, batch.Revision), default);
        }

        await Admit(both ? Original : Revised);
        await Admit(both ? Revised : Original);
        var former = await db.QuerySingleAsync<(long RelationId, Guid First, Guid Second)>("""
            SELECT relation_id, first_attempt, second_attempt
            FROM ingestion.position_revision JOIN knowledge.position_relation ON id = relation_id
            """);
        Assert.NotEqual(Guid.Empty, former.First);
        Assert.NotEqual(Guid.Empty, former.Second);
        Assert.Equal(10, reply.Calls);

        await Admit(Disputed);
        var calls = reply.Calls;
        Assert.Equal(20, calls);
        Assert.Equal((true, false, true, 2), await db.QuerySingleAsync<(bool Active, bool Archived, bool Resumable, int Proofs)>("""
            SELECT EXISTS (SELECT FROM ingestion.position_revision WHERE relation_id = @RelationId AND suspended_at IS NOT NULL),
                   EXISTS (SELECT FROM knowledge.position_revision_history WHERE relation_id = @RelationId),
                   EXISTS (SELECT FROM knowledge.enrichment_request request JOIN ingestion.document d ON d.id = request.input_revision
                           WHERE request.kind = 'document-admission' AND d.sha256 = @digest AND request.next_attempt_at IS NOT NULL),
                   (SELECT count(*) FROM knowledge.document_analysis_attempt
                    WHERE id IN (@First, @Second) AND status = 'response_received' AND payload_redacted_at IS NULL)
            """, new { former.RelationId, former.First, former.Second, digest = DocumentExtraction.Digest(Disputed) }));

        await projection.RebuildAsync(Source, default);
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge WHERE fact_kind = 'position'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE title = 'comptable'"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.active_position_revision"));
        if (next != FollowUp.Withdraw)
        {
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL
                """);
            await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
            await projection.RebuildAsync(Source, default);
            calls += both ? 2 : 1;
            Assert.Equal(calls, reply.Calls);
            var suspended = next is FollowUp.Abstain or FollowUp.Object or FollowUp.InvalidProof or FollowUp.Unanswered;
            var confirmed = next == FollowUp.Exclude;
            Assert.Equal(confirmed ? 1 : 0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.active_position_revision"));
            // Only the completed, three-edition review can replace the earlier pair of proofs.
            Assert.Equal(former.RelationId, await db.QuerySingleAsync<long>(suspended
                ? "SELECT relation_id FROM ingestion.position_revision WHERE suspended_at IS NOT NULL"
                : "SELECT relation_id FROM knowledge.position_revision_history"));
            if (confirmed)
                Assert.Equal(DocumentExtraction.Digest(Original), await db.QuerySingleAsync<string>("""
                    SELECT read_model.position_revision_evidence(observation_id) #>> '{0,sha256}'
                    FROM ingestion.active_position_revision
                    """));
            Assert.Equal(confirmed ? 3 : 4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge WHERE fact_kind = 'position'"));
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.enrichment_request
                    WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL)
                """));
        }

        await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", DocumentExtraction.Digest(Disputed), default);
        await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
        await projection.RebuildAsync(Source, default);
        Assert.Equal(former.RelationId, await db.QuerySingleAsync<long>("SELECT relation_id FROM ingestion.active_position_revision"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge WHERE fact_kind = 'position'"));
        Assert.Equal(DocumentExtraction.Digest(Original), await db.QuerySingleAsync<string>("""
            SELECT read_model.position_revision_evidence(observation_id) #>> '{0,sha256}'
            FROM read_model.position WHERE source = @Source
            """, new { Source }));
        Assert.Equal(calls, reply.Calls);
    });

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
        var available = false;
        var reply = new BatchReplies(body =>
        {
            var input = JsonElement.Parse(body.GetProperty("input").GetString()!);
            if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("candidats", out _))
                return ComparisonAnswer(input.Deserialize<PositionRelationContext>(JsonSerializerOptions.Web)!);
            return ReadingAnswer(input, unavailable: delayedTarget && !available && !unread,
                abstain: pending is PendingTarget.Abstention or PendingTarget.UnreadAbstention);
        });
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
            await CaptureEditionAsync(services, config, luna, text, Array.IndexOf(editions, text));
            if (text == Disputed && unread)
            {
                Assert.Equal(1, await db.ExecuteAsync("""
                    UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() + interval '1 hour'
                    WHERE kind = 'document-admission' AND input_revision = (SELECT id FROM ingestion.document WHERE sha256 = @digest)
                    """, new { digest }));
                continue;
            }
            var admitted = await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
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
            available = true;
            var resumed = await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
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
            await ProfessionalPublicationTests.ResumeBatchesAsync(services, Source, luna);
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

    private static async Task CaptureEditionAsync(IServiceProvider services, IConfiguration config, LunaResponses luna, string text,
        int index, bool independent = false)
    {
        var digest = DocumentExtraction.Digest(text);
        var grant = ProfessionalPublication.Authorizations + $":{index}:";
        config[grant + "Id"] = Source + ":etude";
        config[grant + "Sha256"] = digest;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        config[grant + "Destination"] = luna.Destination;
        var document = new SourceDocument("edition", "France Invest", "Études", "etude",
            "https://www.franceinvest.eu/etude.pdf#page=1", "Étude", "2026-03-20T00:00:00Z", "2026-03-18", "étude.pdf", "Test", digest);
        var capture = independent
            ? new ProfessionalPublication.Piece(document, [text, Independent], ["Page 1", "Page 2"], [])
            : new ProfessionalPublication.Piece(document, [text], ["Page 1"], []);
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, Source, capture, default));
    }

    private static string ComparisonAnswer(PositionRelationContext context, string? skip = null, bool originalOnly = false) =>
        string.Join('\n', context.Candidats.Where(candidate => candidate.Passages[0] != skip).Select(candidate =>
            Judgment(context.Passages[0], candidate.Passages[0], candidate.N, !originalOnly || candidate.Passages[0] == Original)));

    private static string? ReadingAnswer(JsonElement input, bool unavailable = false, bool abstain = false)
    {
        if (input.ValueKind == JsonValueKind.Array)
        {
            var normalized = input[0].TryGetProperty("citations", out var citations);
            var quote = normalized ? citations[0].GetString()! : input[0].GetProperty("texte").GetString()!;
            var answers = quote == Disputed && input.GetArrayLength() > 1 ? WithIndependentHolder() : Reading(quote);
            return answers[normalized ? 1 : 0];
        }
        var passages = input.GetProperty("passages");
        var question = input.GetProperty("proposition");
        var edition = passages[0].GetString()!;
        if (edition == Disputed && unavailable)
            return null;
        if (edition == Disputed && abstain)
            return JsonSerializer.Serialize(new DecisionReview(Holder, "unknown", [], 1), JsonSerializerOptions.Web);
        if (edition == Disputed && passages.GetArrayLength() > 1)
            return WithIndependentHolder()[question.GetProperty("titulaire").GetString() == Holder ? 2 : 3];
        return Reading(edition)[2];
    }

    private static string Judgment(string edition, string prior, int number, bool corrects) =>
        JsonSerializer.Serialize(edition == Revised && corrects
            ? new PositionRelationJudgment(number, 1, Holder, true, "rectification", ["organisme"],
                "Rectificatif", "Atelier des Rivages", null, "Société Exemple", null, null, null, null,
                [new(1, Revised)], [new(1, prior)])
            : new PositionRelationJudgment(number, null, Holder, false, "incertitude", [],
                null, null, null, null, null, null, null, null, [], []), JsonSerializerOptions.Web);

    private static string[] WithIndependentHolder()
    {
        var answers = Reading(Disputed);
        var raw = new RawFact("attribution", [new(2, Independent)]);
        var normalized = new NormalizedFact(2, "exercice", "affirme", "Luc Martin", "comptable", "Société Exemple");
        var verified = new DecisionReview("Luc Martin", "confirmed", [new(2, Independent)], 2,
            Objet: "comptable", Portee: "Société Exemple", Prenom: "Luc", Nom: "Martin");
        return [
            answers[0] + "\n" + JsonSerializer.Serialize(raw),
            answers[1] + "\n" + JsonSerializer.Serialize(normalized, JsonSerializerOptions.Web),
            answers[2], JsonSerializer.Serialize(verified, JsonSerializerOptions.Web)
        ];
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
