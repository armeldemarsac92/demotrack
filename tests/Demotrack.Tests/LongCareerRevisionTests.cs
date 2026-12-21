using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    [PostgreSqlFact]
    public Task LongCareerUncorroboratedCorrectionRetainsTheOriginalAndAdmitsTheIndependentExercise() => CheckMissingAnswerAsync(false);

    [PostgreSqlFact]
    public Task AnUnansweredSupplementKeepsTheOriginalAndStopsAutomaticRetries() => CheckMissingAnswerAsync(true);

    private static Task CheckMissingAnswerAsync(bool unanswered) => WithDatabase(async (database, db) =>
    {
        var fixture = new LongCareerFixture(database, db);
        var settings = fixture.Settings;
        var adapter = fixture.Adapter;
        var projection = fixture.Projection;
        var history = new[] { (Start: "2010", End: "2012") }
            .Concat(Enumerable.Range(0, 20).Select(i => (Start: (1970 + 2 * i).ToString(), End: (1971 + 2 * i).ToString())))
            .ToArray();
        var original = Notice(Hash, history.Select(e => $"{Holder} a exercé comme directrice au Conseil fictif de {e.Start} à {e.End}.").ToArray());
        await fixture.Publish(original, CareerReplies(original, history), 0);
        await fixture.AssertEpisodes(history);

        var correction = $"Pour le premier exercice, lire 2013 au lieu de 2012. {Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013.";
        var independent = $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2022.";
        var challenged = Notice(new string('b', 64), [correction, independent]);
        var replacementReplies = ExerciseReplies(challenged, "2010", "2010", "2013", "2013");
        var independentReplies = ExerciseReplies(challenged, "2020", "2020", "2022", "2022", index: 2);
        var historicalGrant = BiographyCapture.Authorizations + ":0:MayPublish";
        settings[historicalGrant] = "false";
        await fixture.Publish(challenged, replacementReplies.Zip(independentReplies, (left, right) => left + "\n" + right).ToArray(), 1);
        await fixture.AssertEpisodes([.. history, ("2020", "2022")]);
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
        var answer = Serialize(judgment);
        var rest = string.Join("\n", Enumerable.Range(2, 18).Select(Undecided));
        // The first reading of each historical group is reserved before its independent reading.
        // A stray number in the first group cannot answer a question only asked in the second.
        await fixture.Resume([answer + "\n" + Undecided(21), rest, answer, string.Join("\n", rest, Undecided(20), Undecided(21))]);
        Assert.Equal([20, 21], await db.QueryAsync<int>("""
            SELECT DISTINCT candidate FROM knowledge.position_relation WHERE reason = 'candidate-omitted' ORDER BY candidate
            """));
        await fixture.AssertEpisodes([.. history, ("2020", "2022")]);
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.active_position_revision"));
        if (unanswered)
        {
            await fixture.Resume([Undecided(20), Undecided(20)]);
            await fixture.AssertEpisodes([.. history, ("2020", "2022")]);
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.active_position_revision"));
            Assert.Equal(21, await db.QuerySingleAsync<int>("""
                SELECT candidate FROM knowledge.position_relation r
                JOIN knowledge.document_analysis_attempt a ON a.id = r.first_attempt
                WHERE r.reason = 'supplement-inconclusive' AND a.status = 'response_received'
                """));
            await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
            await fixture.Resume([]);
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
            Assert.Equal(12, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            return;
        }
        Assert.Equal("accepted", (await fixture.Resume([Undecided(20), Undecided(21)])).Outcome);
        await fixture.AssertEpisodes([.. history.Skip(1), ("2010", "2013"), ("2020", "2022")]);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("SELECT count(DISTINCT previous_id) FROM knowledge.position_relation WHERE first_attempt IS NOT NULL"));
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        var replay = await BiographyNotices.ResumeAsync(database, settings, adapter, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", replay?.Outcome);
        Assert.Equal(12, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(database).WithdrawAsync(adapter.Source, "observation", ExerciseKey("2010", "2012"), default);
        Assert.True(await projection.RebuildAsync(adapter.Source, default));
        await fixture.AssertEpisodes([.. history.Skip(1), ("2020", "2022")]);
    });

    [PostgreSqlFact]
    public Task LongCareerInterruptedBatchCannotConfirmAnEllipticalCorrection() =>
        CheckEllipticalLongCareerAsync(missingGrant: null);

    [PostgreSqlFact]
    public Task LongCareerLateFirstGrantRevealsACompetingTarget() =>
        CheckEllipticalLongCareerAsync(missingGrant: 0);

    [PostgreSqlFact]
    public Task LongCareerLateSecondGrantConfirmsAUniqueTarget() =>
        CheckEllipticalLongCareerAsync(missingGrant: 1);

    private static Task CheckEllipticalLongCareerAsync(int? missingGrant) => WithDatabase(async (database, db) =>
    {
        var fixture = new LongCareerFixture(database, db);
        var history = Enumerable.Range(0, 19).Select(i => (Start: (1970 + 2 * i).ToString(), End: (1971 + 2 * i).ToString()))
            .Append((Start: "2010", End: "2012")).ToArray();
        var original = Notice(Hash, history.Select(e => $"{Holder} a exercé comme directrice au Conseil fictif de {e.Start} à {e.End}.").ToArray());
        await fixture.Publish(original, CareerReplies(original, history), 0);
        var secondText = $"Lors d’un autre exercice distinct, {Holder} a exercé comme directrice au Conseil fictif de 2011 à 2012.";
        var second = Notice(new string('b', 64), [secondText]);
        // Two editions supply the last two exercises, so that only the second
        // comparison batch requires the second historical grant.
        var different = new PositionRelationJudgment(20, 1, Holder, true, "nouvel_exercice", [], secondText, null,
            "directrice", "Conseil fictif", new("2011", "2011"), new("2012", "2012"),
            new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, secondText)], [new(1, Holder), new(2, original.Passages[^1])]);
        var compared = string.Join("\n", Enumerable.Range(1, 19).Select(Undecided).Append(Serialize(different)));
        await fixture.Publish(second, [.. ExerciseReplies(second, "2011", "2011", "2012", "2012"), compared, compared], 1);
        var originals = history.Append(("2011", "2012")).ToArray();
        await fixture.AssertEpisodes(originals);

        var unique = missingGrant == 1;
        var designation = unique ? "l’exercice commencé en 2010" : "l’exercice de direction terminé en 2012";
        var correction = $"Pour {designation}, lire 2013 au lieu de 2012.";
        var independent = $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2022.";
        var challenged = Notice(new string('c', 64), [correction, independent]);
        var firstAnswer = string.Join("\n", Enumerable.Range(1, 19).Select(Undecided)
            .Append(Serialize(Judgment(20, "2010", original.Passages[^1]))));
        var otherAnswer = unique ? Undecided(21) : Serialize(Judgment(21, "2011", secondText));
        var historicalGrant = BiographyCapture.Authorizations + $":{missingGrant}:MayPublish";
        var replies = ExerciseReplies(challenged, "2020", "2020", "2022", "2022", index: 2);
        // The extracted 2020–2022 exercise is the first and only fact, cited
        // in passage 3. The rectification supplies no current proposal.
        for (var i = 1; i < replies.Length; i++)
        {
            var reading = JsonNode.Parse(replies[i])!.AsObject();
            reading["n"] = 1;
            replies[i] = reading.ToJsonString();
        }
        if (missingGrant is not null)
            fixture.Settings[historicalGrant] = "false";
        // Either batch can supply the only available judgment. The other
        // comparison is forbidden or interrupted before its first answer.
        var available = missingGrant == 0 ? otherAnswer : firstAnswer;
        string?[] submissions = [.. replies, available, available];
        await fixture.Publish(challenged, missingGrant is null ? [.. replies, available, null, available] : submissions, 2);

        var retained = originals.Append(("2020", "2022")).ToArray();
        var revised = retained.Where(e => e != ("2010", "2012")).Append(("2010", "2013")).ToArray();
        await fixture.AssertEpisodes(retained);
        await AssertConfirmations(0);
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_relation WHERE reason = 'couverture incomplète'"));
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("""
            SELECT count(DISTINCT r.previous_id) FROM knowledge.position_relation r
            JOIN ingestion.document d ON d.id = r.document_id WHERE d.sha256 = @sha
            """, new { sha = challenged.Document.Sha256 }));
        Assert.Equal(2, await RelationResponses());
        if (missingGrant is not null)
        {
            Assert.Empty(await db.QueryAsync<Guid>("""
                SELECT a.id FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                JOIN ingestion.document d ON d.id = b.input_document_id
                JOIN knowledge.document_analysis_dependency dep ON dep.attempt_id = a.id
                JOIN ingestion.document historical ON historical.id = dep.document_id
                WHERE a.contract_version = 'position-relations-v1' AND d.sha256 = @current AND historical.sha256 = @historical
                """, new { current = challenged.Document.Sha256, historical = missingGrant == 0 ? Hash : second.Document.Sha256 }));
            fixture.Settings[historicalGrant] = "true";
            var restored = missingGrant == 0 ? firstAnswer : otherAnswer;
            await fixture.Resume([restored, restored]);
        }
        else
        {
            // Make the scheduled retry due after the simulated refusal. Both readings
            // of this historical group must then arrive through the batch worker.
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE contract_version = 'position-relations-v1' AND status = 'retryable_failure'
                """));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-facts' AND outcome = 'openai-rejected'
                """);
            await fixture.Resume([otherAnswer, otherAnswer]);
        }
        await fixture.AssertEpisodes(unique ? revised : retained);
        await AssertConfirmations(unique ? 1 : 0);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
        Assert.Equal(4, await RelationResponses());
        Assert.Equal(unique ? 1 : 0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.position_relation r JOIN ingestion.document d ON d.id = r.document_id
            WHERE d.sha256 = @sha AND verdict = 'rectification' AND reason IS NULL
            """, new { sha = challenged.Document.Sha256 }));
        var attempts = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        Assert.Equal("unchanged", (await fixture.Resume([])).Outcome);
        Assert.Equal(attempts, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(database).WithdrawAsync(fixture.Adapter.Source, "observation", ExerciseKey("2010", "2012"), default);
        Assert.True(await fixture.Projection.RebuildAsync(fixture.Adapter.Source, default));
        await fixture.AssertEpisodes(retained.Where(e => e != ("2010", "2012")).ToArray());

        PositionRelationJudgment Judgment(int candidate, string start, string historical) => new(candidate, null, Holder, true,
            "rectification", ["fin"], "lire 2013 au lieu de 2012", designation, null, null, null, new("2013", "2013"),
            new(start, start), new("2012", "2012"), [new(1, Holder), new(2, correction)], [new(1, Holder), new(2, historical)]);

        Task<int> RelationResponses() => db.ExecuteScalarAsync<int>("""
            SELECT count(DISTINCT a.id) FROM knowledge.document_analysis_attempt a
            JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id JOIN ingestion.document d ON d.id = b.input_document_id
            WHERE d.sha256 = @sha AND a.contract_version = 'position-relations-v1' AND a.status = 'response_received'
            """, new { sha = challenged.Document.Sha256 });

        async Task AssertConfirmations(int expected)
        {
            Assert.Equal(expected, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            Assert.Equal(expected, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_correction_review WHERE state = 'confirmed'"));
        }
    });

    [PostgreSqlFact]
    public Task TwoEllipticalCorrectionsRecoverOneOmittedReading() => CheckOmittedEllipticalCorrectionAsync(false);

    [PostgreSqlFact]
    public Task TwoEllipticalCorrectionsRecoverTwoOmittedReadings() => CheckOmittedEllipticalCorrectionAsync(true);

    private static Task CheckOmittedEllipticalCorrectionAsync(bool both) => WithDatabase(async (database, db) =>
    {
        var fixture = new LongCareerFixture(database, db);
        (string Start, string End)[] history = [("2010", "2012"), ("2020", "2022")];
        var original = Notice(Hash, history.Select(e => $"{Holder} a exercé comme directrice au Conseil fictif de {e.Start} à {e.End}.").ToArray());
        await fixture.Publish(original, CareerReplies(original, history), 0);
        await fixture.AssertEpisodes(history);

        string[] changes =
        [
            "Pour l’exercice commencé en 2010, lire 2013 au lieu de 2012.",
            "Pour l’exercice commencé en 2020, lire 2023 au lieu de 2022."
        ];
        var revised = Notice(new string('b', 64), [.. changes, $"{Holder} a exercé comme trésorière au Conseil fictif de 2025 à 2026."]);
        var replies = ExerciseReplies(revised, "2025", "2025", "2026", "2026", index: 3, title: "trésorière");
        // The only proposal is the independent exercise, from passage 4.
        for (var i = 1; i < replies.Length; i++)
        {
            var reading = JsonNode.Parse(replies[i])!.AsObject();
            reading["n"] = 1;
            replies[i] = reading.ToJsonString();
        }
        var first = Correction(1, "2013");
        var second = Correction(2, "2023");
        await fixture.Publish(revised, [.. replies, first, both ? first : first + "\n" + second], 1);
        await fixture.AssertEpisodes([("2010", "2013"), ("2020", "2022"), ("2025", "2026")]);
        Assert.Equal("trésorière", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position WHERE effective_from = '2025-01-01'"));
        var initial = await RelationAttemptsAsync();
        Assert.Equal([1, 2], initial.Select(a => a.Generation));
        Assert.Equal([1], initial[0].Candidates);
        Assert.Equal(both ? [1] : new[] { 1, 2 }, initial[1].Candidates);
        var accepted = Assert.Single(await ActiveRevisionsAsync());
        Assert.Equal(("2010", "2013", initial[0].Id, initial[1].Id), accepted);

        if (both)
        {
            // Recreate the closed capture left by the former coverage rule.
            await db.ExecuteAsync("""
                DELETE FROM knowledge.position_relation WHERE reason = 'candidate-omitted';
                UPDATE ingestion.biography_capture SET completed = true, correction_fingerprint = repeat('0', 64);
                UPDATE knowledge.enrichment_request SET next_attempt_at = NULL WHERE kind = 'document-admission';
                """);
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, fixture.Settings, fixture.Adapter,
                [revised], [], 1, revised.Document.Sha256, Acquired.AddMinutes(2), default)).Outcome);
            await fixture.Resume([]);
        }
        var pending = await db.QuerySingleAsync<(bool Omitted, bool Completed, bool Resumable)>("""
            SELECT EXISTS (
                SELECT FROM knowledge.position_relation r
                JOIN ingestion.position_observation p ON p.observation_id = r.previous_id
                WHERE r.document_id = request.input_revision AND r.candidate = 2 AND p.effective_to = '2022-01-01'
                  AND r.reason = 'candidate-omitted' AND r.first_attempt = @First AND r.second_attempt = @Second),
                (SELECT completed FROM ingestion.biography_capture),
                request.next_attempt_at IS NOT NULL
            FROM knowledge.enrichment_request request JOIN ingestion.document d ON d.id = request.input_revision
            WHERE request.kind = 'document-admission' AND d.sha256 = @sha
            """, new { sha = revised.Document.Sha256, First = initial[0].Id, Second = initial[1].Id });
        Assert.Equal((Omitted: true, Completed: false, Resumable: true), pending);

        Assert.Equal("accepted", (await fixture.Resume(both ? [second, second] : [second])).Outcome);
        await fixture.AssertEpisodes([("2010", "2013"), ("2020", "2023"), ("2025", "2026")]);
        var completed = await RelationAttemptsAsync();
        Assert.Equal(both ? [1, 2, 5, 6] : new[] { 1, 2, 5 }, completed.Select(a => a.Generation));
        Assert.Equal(initial.Select(a => a.Id), completed.Take(2).Select(a => a.Id));
        foreach (var supplement in completed.Skip(2))
        {
            Assert.Equal([2], supplement.Candidates);
            Assert.Equal("[2]", supplement.Supplement);
        }
        Assert.Equal(new[]
        {
            accepted,
            ("2020", "2023", completed[2].Id, both ? completed[3].Id : initial[1].Id)
        }, await ActiveRevisionsAsync());
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_correction_review WHERE state = 'confirmed'"));
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture"));
        Assert.False(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM knowledge.enrichment_request WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL)
            """));
        await AssertEvidenceAsync("2010", 1);
        await AssertEvidenceAsync("2020", 2);

        var count = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        Assert.Equal("unchanged", (await fixture.Resume([])).Outcome);
        Assert.Equal(count, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(database).WithdrawAsync(fixture.Adapter.Source, "observation", ExerciseKey("2020", "2022"), default);
        Assert.True(await fixture.Projection.RebuildAsync(fixture.Adapter.Source, default));
        await fixture.AssertEpisodes([("2010", "2013"), ("2025", "2026")]);
        await AssertEvidenceAsync("2010", 1);

        string Correction(int candidate, string end)
        {
            var period = history[candidate - 1];
            return Serialize(new(candidate, null, Holder, true, "rectification", ["fin"],
                $"lire {end} au lieu de {period.End}", $"l’exercice commencé en {period.Start}", null, null, null,
                new(end, end), new(period.Start, period.Start), new(period.End, period.End),
                [new(1, Holder), new(candidate + 1, changes[candidate - 1])], [new(1, Holder), new(2, original.Passages[candidate])]));
        }

        async Task<(Guid Id, int Generation, int[] Candidates, string? Supplement)[]> RelationAttemptsAsync() =>
            (await db.QueryAsync<(Guid, int, int[], string?)>("""
                SELECT DISTINCT a.id, a.conversion_generation,
                    ARRAY(SELECT (j->>'candidat')::int FROM jsonb_array_elements(a.anchored_facts) j ORDER BY (j->>'candidat')::int),
                    ((a.request_json::jsonb->>'input')::jsonb->'aCompleter')::text
                FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                JOIN ingestion.document d ON d.id = b.input_document_id
                WHERE d.sha256 = @sha AND a.contract_version = 'position-relations-v1' AND a.status = 'response_received'
                ORDER BY a.conversion_generation
                """, new { sha = revised.Document.Sha256 })).ToArray();

        Task<IEnumerable<(string Start, string End, Guid First, Guid Second)>> ActiveRevisionsAsync() =>
            db.QueryAsync<(string, string, Guid, Guid)>("""
                SELECT p.effective_from_raw, p.effective_to_raw, r.first_attempt, r.second_attempt
                FROM ingestion.active_position_revision v
                JOIN read_model.position visible ON visible.observation_id = v.observation_id
                JOIN knowledge.position_relation r ON r.id = v.relation_id
                JOIN ingestion.position_observation p ON p.observation_id = v.observation_id
                ORDER BY p.effective_from
                """);

        async Task AssertEvidenceAsync(string start, int passage) => Assert.Equal(
            (revised.Document.Sha256, Hash, $"Parcours professionnel, {fixture.Adapter.PassageLabel}{passage}", "fin"),
            await db.QuerySingleAsync<(string CurrentSha, string HistoricalSha, string HistoricalLocator, string Field)>("""
                SELECT d.sha256, proof #>> '{0,sha256}', proof #>> '{0,locator}', proof #>> '{0,correctedFields,0}'
                FROM read_model.position p JOIN ingestion.observation_document l USING(observation_id)
                JOIN ingestion.document d ON d.id = l.document_id
                CROSS JOIN LATERAL read_model.position_revision_evidence(p.observation_id) proof
                WHERE to_char(p.effective_from, 'YYYY') = @start
                """, new { start }));
    });

    private static string Serialize(PositionRelationJudgment judgment) => JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web);

    // Both readings explicitly address every other candidate, including the last batch.
    private static string Undecided(int candidate) => Serialize(new(candidate, null, Holder, false, "incertitude", [],
        null, null, null, null, null, null, null, null, [], []));

    private static string[] CareerReplies(BiographyCaptureNotice notice, (string Start, string End)[] history)
    {
        var readings = history.Select((e, i) => ExerciseReplies(notice, e.Start, e.Start, e.End, e.End, index: i + 1)).ToArray();
        return Enumerable.Range(0, 3).Select(i => string.Join("\n", readings.Select(r => r[i]))).ToArray();
    }

    private static BiographyCaptureNotice Notice(string sha, string[] passages) => new(Reference,
        Document(Reference, "https://example.test/notices/" + Reference) with { Id = Reference + ":" + sha, Sha256 = sha },
        "2026-10-25", Holder, "Parcours professionnel", [Holder, .. passages], Enumerable.Range(0, passages.Length + 1).ToArray());

    private sealed class LongCareerFixture(NpgsqlDataSource database, NpgsqlConnection db)
    {
        internal BiographyNotices.ReadingAdapter Adapter { get; } = BiographyNotices.Ecologie with
        {
            Publication = new("career-fixture", "https://example.test/notices", BiographyEpisodeAnchor.CareerEntry),
            Corroborate = null
        };
        internal ConfigurationManager Settings { get; } = ReadingSettings();
        internal IdentityProjection Projection { get; } = new(database);

        internal async Task Publish(BiographyCaptureNotice notice, string?[] replies, int ordinal)
        {
            var sha = notice.Document.Sha256;
            Permit(Settings, notice.Id, sha, ordinal, Adapter.Source);
            for (var i = 1; i < notice.Passages.Length; i++)
                Settings[BiographyCapture.Authorizations + $":{ordinal}:Passages:{i - 1}"] = i.ToString();
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, Settings, Adapter,
                [notice], [], 1, sha, Acquired.AddMinutes(ordinal), default)).Outcome);
            Assert.Equal("accepted", (await Resume(replies)).Outcome);
        }

        internal async Task<SnapshotResult> Resume(string?[] replies)
        {
            var result = await ResumeWithRepliesAsync(database, Settings, Adapter, replies);
            Assert.NotNull(result);
            Assert.Contains(result.Outcome, new[] { "accepted", "unchanged" });
            if (result.Outcome == "accepted")
                await Projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, Adapter.Source, result.Revision), default);
            return result;
        }

        internal async Task AssertEpisodes((string Start, string End)[] expected) => Assert.Equal(expected.OrderBy(e => e.Start),
            await db.QueryAsync<(string Start, string End)>("""
                SELECT to_char(effective_from, 'YYYY'), to_char(effective_to, 'YYYY')
                FROM read_model.position ORDER BY effective_from, effective_to
                """));
    }
}
