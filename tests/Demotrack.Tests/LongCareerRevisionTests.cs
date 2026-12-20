using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    [PostgreSqlFact]
    public Task LongCareerUncorroboratedCorrectionRetainsTheOriginalAndAdmitsTheIndependentExercise() => WithDatabase(async (database, db) =>
    {
        var adapter = BiographyNotices.Ecologie with
        {
            Publication = new("career-fixture", "https://example.test/notices", BiographyEpisodeAnchor.CareerEntry),
            Corroborate = null
        };
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        var history = new[] { (Start: "2010", End: "2012") }
            .Concat(Enumerable.Range(0, 20).Select(i => (Start: (1970 + 2 * i).ToString(), End: (1971 + 2 * i).ToString())))
            .ToArray();
        var original = Notice(Hash, history.Select(e => $"{Holder} a exercé comme directrice au Conseil fictif de {e.Start} à {e.End}.").ToArray());
        var readings = history.Select((e, i) => ExerciseReplies(original, e.Start, e.Start, e.End, e.End, index: i + 1)).ToArray();
        await Publish(original, Enumerable.Range(0, 3).Select(i => string.Join("\n", readings.Select(r => r[i]))).ToArray(), 0);
        await AssertEpisodes(history);

        var correction = $"Pour le premier exercice, lire 2013 au lieu de 2012. {Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013.";
        var independent = $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2022.";
        var challenged = Notice(new string('b', 64), [correction, independent]);
        var replacementReplies = ExerciseReplies(challenged, "2010", "2010", "2013", "2013");
        var independentReplies = ExerciseReplies(challenged, "2020", "2020", "2022", "2022", index: 2);
        var historicalGrant = BiographyCapture.Authorizations + ":0:MayPublish";
        settings[historicalGrant] = "false";
        await Publish(challenged, replacementReplies.Zip(independentReplies, (left, right) => left + "\n" + right).ToArray(), 1);
        await AssertEpisodes([.. history, ("2020", "2022")]);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
        Assert.Equal(6, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        // The compatible exercise is the last in chronological order. Once
        // authorized it is the first target, ahead of the other twenty.
        settings[historicalGrant] = "true";
        var proposal = string.CompareOrdinal(ExerciseKey("2010", "2013"), ExerciseKey("2020", "2022")) < 0 ? 1 : 2;
        var judgment = new PositionRelationJudgment(1, proposal, Holder, true, "rectification", ["fin"],
            "lire 2013 au lieu de 2012", "le premier exercice", null, null, null, new("2013", "2013"),
            new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, correction)], [new(1, Holder), new(2, original.Passages[1])]);
        var answer = JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web);
        await Resume([answer, answer, "", ""]);
        await AssertEpisodes([.. history.Skip(1), ("2010", "2013"), ("2020", "2022")]);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("SELECT count(DISTINCT previous_id) FROM knowledge.position_relation WHERE first_attempt IS NOT NULL"));
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        var replay = await BiographyNotices.ResumeAsync(database, settings, adapter, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", replay?.Outcome);
        Assert.Equal(10, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(database).WithdrawAsync(adapter.Source, "observation", ExerciseKey("2010", "2012"), default);
        Assert.True(await projection.RebuildAsync(adapter.Source, default));
        await AssertEpisodes([.. history.Skip(1), ("2020", "2022")]);

        BiographyCaptureNotice Notice(string sha, string[] passages) => new(Reference,
            Document(Reference, "https://example.test/notices/" + Reference) with { Id = Reference + ":" + sha, Sha256 = sha },
            "2026-10-25", Holder, "Parcours professionnel", [Holder, .. passages], Enumerable.Range(0, passages.Length + 1).ToArray());

        async Task Publish(BiographyCaptureNotice notice, string[] replies, int ordinal)
        {
            var sha = notice.Document.Sha256;
            Permit(settings, notice.Id, sha, ordinal, adapter.Source);
            for (var i = 1; i < notice.Passages.Length; i++)
                settings[BiographyCapture.Authorizations + $":{ordinal}:Passages:{i - 1}"] = i.ToString();
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter,
                [notice], [], 1, sha, Acquired.AddMinutes(ordinal), default)).Outcome);
            await Resume(replies);
        }

        async Task Resume(string[] replies)
        {
            using var provider = new HttpClient(new Replies(replies));
            var result = await BiographyNotices.ResumeAsync(database, settings, adapter,
                new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
            Assert.Equal("accepted", result?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, adapter.Source, result.Revision), default);
        }

        async Task AssertEpisodes((string Start, string End)[] expected) => Assert.Equal(expected.OrderBy(e => e.Start),
            await db.QueryAsync<(string Start, string End)>("""
                SELECT to_char(effective_from, 'YYYY'), to_char(effective_to, 'YYYY')
                FROM read_model.position ORDER BY effective_from, effective_to
                """));
    });
}
