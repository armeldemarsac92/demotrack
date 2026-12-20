using System.Text.Json;
using System.Text.Json.Nodes;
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
    public Task BiographyCollectionCoverageResumesAfterWithdrawalOfTheMissingTarget() => CheckCoverageAsync(true);

    [PostgreSqlFact]
    public Task BiographyCollectionCoverageIncludesTheDelayedTargetBeforeComparing() => CheckCoverageAsync(false);

    [PostgreSqlFact]
    public Task BiographyCollectionCoverageIncludesTheNewerTargetWhenTheAmendmentArrivesFirst() =>
        CheckCoverageAsync(false, reversed: true);

    private static Task CheckCoverageAsync(bool interrupted, bool reversed = false) => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var adapter = BiographyNotices.Ecologie;
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);

        var unreadSha = new string('b', 64);
        var unread = Notice(unreadSha, $"{Holder} a exercé comme trésorière au Conseil fictif de 2008 à 2012.");
        const string text = "Pour l’exercice achevé en 2012, lire 2013 au lieu de 2012.";
        var sha = new string('c', 64);
        var current = Notice(sha, text);
        Permit(settings, Reference, unreadSha, 1, Source);
        Permit(settings, Reference, sha, 2, Source);
        if (reversed)
            await BiographyCapture.StageAsync(database, settings, adapter, [current], [], 1, sha,
                Acquired.AddMinutes(1), default);
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter,
            [unread], [], 1, unreadSha, Acquired.AddMinutes(reversed ? 2 : 1), default)).Outcome);
        if (interrupted)
            Assert.Null(await Resume([null]));
        var unreadId = await db.ExecuteScalarAsync<long>("SELECT id FROM ingestion.document WHERE sha256 = @unreadSha", new { unreadSha });
        Assert.Contains(unreadId, await BiographyCapture.AllowedAsync(db, settings, Source, [unreadId], default));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = @Source", new { Source }));

        // The designation can refer to either exercise: both ended in 2012.
        var oldText = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2012.";
        if (!reversed)
            await BiographyCapture.StageAsync(database, settings, adapter, [current], [], 1, sha,
                Acquired.AddMinutes(2), default);
        if (!interrupted)
        {
            var other = JsonSerializer.Serialize(new PositionRelationJudgment(1, 1, Holder, true, "nouvel_exercice", [],
                "trésorière", null, "trésorière", "Conseil fictif", new("2008", "2008"), new("2012", "2012"),
                new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, unread.Passages[1])],
                [new(1, Holder), new(2, oldText)]), JsonSerializerOptions.Web);
            var incoming = ExerciseReplies(unread, "2008", "2008", "2012", "2012", title: "trésorière");
            var prior = await Resume(reversed ? ["", .. incoming, other, other] : [.. incoming, other, other]);
            Assert.Equal("accepted", prior?.Outcome);
            var contested = Correction(1, "2008", unread.Passages[1]) + "\n" + Correction(2, "2010", oldText);
            await Resume(reversed ? [contested, contested] : ["", contested, contested]);
            Assert.Null(await Resume([]));
            await projection.RebuildAsync(Source, default);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE effective_to = '2012-01-01'"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_relation WHERE reason = 'cible concurrente'"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
            return;
        }

        await Resume([""]);
        var eligible = (await BiographyCapture.AllowedAsync(db, settings, Source, [unreadId], default)).Contains(unreadId);
        var end = await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position");
        var revisions = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision");
        Assert.Equal((StillEligible: true, PublishedEnd: "2012-01-01", Revisions: 0),
            (StillEligible: eligible, PublishedEnd: end, Revisions: revisions));

        await new SnapshotStore(database).WithdrawAsync(Source, "document", unreadSha, default);
        Assert.Empty(await BiographyCapture.AllowedAsync(db, settings, Source, [unreadId], default));
        Assert.False(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM ingestion.deferred_biography_notice WHERE input_id = @unreadId
                UNION ALL SELECT FROM knowledge.enrichment_request
                WHERE kind = 'document-admission' AND input_revision = @unreadId AND next_attempt_at IS NOT NULL)
            """, new { unreadId }));
        var answer = Correction(1, "2010", oldText);
        Assert.Equal("accepted", (await Resume([answer, answer]))?.Outcome);
        Assert.Null(await Resume([]));
        await projection.RebuildAsync(Source, default);
        Assert.Equal("2013-01-01", await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));
        Assert.Equal(7, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        async Task<SnapshotResult?> Resume(string?[] replies)
        {
            using var provider = new HttpClient(new Replies(replies));
            var result = await BiographyNotices.ResumeAsync(database, settings, adapter,
                new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
            if (result?.BatchId is { } batch && result.Outcome == "accepted")
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, Source, result.Revision), default);
            return result;
        }

        string Correction(int index, string start, string prior) => JsonSerializer.Serialize(
            new PositionRelationJudgment(index, null, Holder, true, "rectification", ["fin"],
                "lire 2013 au lieu de 2012", "l’exercice achevé en 2012", null, null, null, new("2013", "2013"),
                new(start, start), new("2012", "2012"), [new(1, Holder), new(2, text)], [new(1, Holder), new(2, prior)]),
            JsonSerializerOptions.Web);

        BiographyCaptureNotice Notice(string digest, string passage) => new(Reference,
            Document(Reference, Url) with { Id = Reference + ":" + digest, Sha256 = digest },
            "2026-10-25", Holder, "Parcours professionnel", [Holder, passage], [0, 1]);
    });

    [PostgreSqlFact]
    public Task BiographyCollectionCoverageDoesNotRepublishUnfinishedAmendmentsAheadOfAnotherHolder() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        await PublishExercise(database, settings, ("2010", "2012", Hash), 0);
        var adapter = BiographyNotices.Ecologie;
        var amended = Notice(Reference, Holder, "Lire 2013 au lieu de 2012.", 'b');
        var further = Notice(Reference, Holder, "Lire 2014 au lieu de 2012.", 'c');
        var other = Notice("independent", "Morgan Exemple",
            "Morgan Exemple a exercé comme directrice au Conseil fictif de juin 2021 à août 2022.", 'd');
        await Stage(amended, 1);
        await Resume(["", null]);
        await Stage(further, 2);
        await Stage(other, 3);
        await Resume(["", .. ExerciseReplies(other)]);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.person_observation WHERE given_name = 'Morgan'
            """));
        var count = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch");
        await Resume([]);
        await Resume([]);
        Assert.Equal(count, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));

        BiographyCaptureNotice Notice(string id, string name, string text, char hash) => new(id,
            Document(id, id == Reference ? Url : "https://www.ecologie.gouv.fr/independent") with { Sha256 = new string(hash, 64) },
            "2026-10-25", name, "Parcours professionnel", [name, text], [0, 1]);

        async Task Stage(BiographyCaptureNotice notice, int n)
        {
            Permit(settings, notice.Id, notice.Document.Sha256, n, Source);
            await BiographyCapture.StageAsync(database, settings, adapter, [notice], [], 1, notice.Document.Sha256, Acquired.AddMinutes(n), default);
        }

        async Task Resume(string?[] replies)
        {
            using var provider = new HttpClient(new Replies(replies));
            await BiographyNotices.ResumeAsync(database, settings, adapter,
                new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
        }
    });

    [PostgreSqlFact]
    public Task InterruptedComparisonRetainsTheOriginalAndAdmitsTheIndependentExercise() =>
        CompareCareerEntryAsync("interrupted");

    [PostgreSqlFact]
    public Task InvalidHistoricalTargetHoldsOnlyThePotentialAmendment() =>
        CompareCareerEntryAsync("invalid");

    [PostgreSqlFact]
    public Task UnavailableFirstComparisonHoldsOnlyThePotentialAmendment() =>
        CompareCareerEntryAsync("first");

    [PostgreSqlFact]
    public Task AbstainingFirstComparisonHoldsOnlyThePotentialAmendment() =>
        CompareCareerEntryAsync("abstain");

    [PostgreSqlFact]
    public Task CorroboratedShorterRepetitionDoesNotCreateAnUndatedSecondExercise() =>
        CompareCareerEntryAsync("repeated");

    private static Task CompareCareerEntryAsync(string scenario) => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);

        var sha = new string('b', 64);
        Permit(settings, Reference, sha, 1, Source);
        settings[BiographyCapture.Authorizations + ":1:Passages:1"] = "2";
        var repeated = scenario == "repeated";
        var current = repeated ? $"{Holder} a exercé comme directrice au Conseil fictif à partir de 2010." :
            $"Pour le premier exercice, lire 2013 au lieu de 2012. {Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013.";
        var independent = $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2022.";
        var input = new BiographyCaptureNotice(Reference, Document(Reference, Url) with { Id = Reference + ":" + sha, Sha256 = sha },
            "2026-10-25", Holder, "Parcours professionnel", [Holder, current, independent], [0, 1, 2]);
        var oldText = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2012.";
        var a = ExerciseReplies(input, "2010", "2010", "2013", "2013");
        var b = ExerciseReplies(input, "2020", "2020", "2022", "2022", index: 2);
        // Proposal numbers follow stable role keys, independently of passage order.
        var key = ExerciseKey("2010", repeated ? null : "2013");
        var number = string.CompareOrdinal(key, ExerciseKey("2020", "2022")) < 0 ? 1 : 2;
        if (repeated)
            for (var i = 1; i < a.Length; i++)
            {
                var value = JsonNode.Parse(a[i])!.AsObject();
                value["fin"] = null;
                a[i] = value.ToJsonString();
            }
        var judgment = new PositionRelationJudgment(scenario == "invalid" ? 999 : 1, number, Holder, true,
            "rectification", ["fin"], "lire 2013 au lieu de 2012", "le premier exercice", null, null, null, new("2013", "2013"),
            new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, current)], [new(1, Holder), new(2, oldText)]);
        if (repeated)
            judgment = judgment with
            {
                Verdict = "repetition",
                Portee = [],
                Lien = current,
                Renvoi = null,
                Fonction = "directrice",
                Organisme = "Conseil fictif",
                Debut = new("2010", "2010"),
                Fin = null
            };
        var answer = JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web);
        const string sibling = "notice-independent";
        var siblingSha = new string('c', 64);
        Permit(settings, sibling, siblingSha, 2, Source);
        var other = new BiographyCaptureNotice(sibling, Document(sibling, "https://example.test/notices/" + sibling) with
        { Id = sibling + ":" + siblingSha, Sha256 = siblingSha }, "2026-10-25", "Morgan Exemple", "Parcours professionnel",
            ["Morgan Exemple", "Morgan Exemple a exercé comme directrice au Conseil fictif de 2015 à 2018."], [0, 1]);
        using var provider = new HttpClient(new Replies([.. a.Zip(b, (left, right) => left + "\n" + right),
            .. ExerciseReplies(other, "2015", "2015", "2018", "2018"),
            scenario switch { "first" => null, "abstain" => "", _ => answer }, scenario == "interrupted" ? null : answer]));
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie, [input, other], [], 2, sha,
            Acquired.AddMinutes(1), default);
        var result = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
            new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
        Assert.Equal("accepted", result?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        Assert.Equal(["2012", "2018", "2022"], await db.QueryAsync<string>(
            "SELECT to_char(effective_to,'YYYY') FROM read_model.position ORDER BY effective_to NULLS LAST"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position p JOIN ingestion.observation_document l USING(observation_id)
            JOIN ingestion.document d ON d.id = l.document_id WHERE p.effective_to = DATE '2012-01-01' AND d.sha256 = @Hash
            """, new { Hash }));
        Assert.Equal(scenario == "repeated" ? "repetition" : null,
            await db.QuerySingleOrDefaultAsync<string?>("SELECT verdict FROM knowledge.position_relation WHERE verdict IS NOT NULL"));
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM knowledge.position_relation WHERE previous_id IS NOT NULL)"));
    });

    [PostgreSqlFact]
    public Task ReplayingOneConfirmedCorrectionKeepsTheOtherContestedChangePending() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        await PublishExercise(database, settings, ("2010", "2012", Hash), 0);
        await PublishExercise(database, settings, ("2020", "2022", new string('b', 64)), 1);

        var sha = new string('c', 64);
        Permit(settings, Reference, sha, 2, Source);
        settings[BiographyCapture.Authorizations + ":2:Passages:1"] = "2";
        var first = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013. Pour le premier exercice, lire 2013 au lieu de 2012.";
        var other = $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2023. Pour le second exercice, lire 2023 au lieu de 2022.";
        var notice = new BiographyCaptureNotice(Reference, Document(Reference, Url) with { Id = Reference + ":" + sha, Sha256 = sha },
            "2026-10-25", Holder, "Parcours professionnel", [Holder, first, other], [0, 1, 2]);
        var a = ExerciseReplies(notice, "2010", "2010", "2013", "2013");
        var b = ExerciseReplies(notice, "2020", "2020", "2023", "2023", index: 2);
        var order = string.CompareOrdinal(ExerciseKey("2010", "2013"), ExerciseKey("2020", "2023")) < 0 ? 1 : 2;
        var confirmed = Relation(1, order, "premier", "2010", "2012", "2013", first);
        var contested = Relation(2, 3 - order, "second", "2020", "2022", "2023", other);
        using var provider = new HttpClient(new Replies([.. a.Zip(b, (left, right) => left + "\n" + right),
            confirmed + "\n" + contested, confirmed]));
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie, [notice], [], 1, sha,
            Acquired.AddMinutes(2), default);
        var result = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
            new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
        Assert.Equal("accepted", result?.Outcome);
        var attempts = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        var replay = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
            new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", replay?.Outcome);
        Assert.Equal(attempts, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.Equal(["2013", "2022"], await db.QueryAsync<string>(
            "SELECT effective_to_raw FROM ingestion.position_observation WHERE batch_id = @BatchId ORDER BY effective_from", new { result!.BatchId }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_revision"));

        string Relation(int candidate, int proposal, string ordinal, string start, string prior, string end, string passage) =>
            JsonSerializer.Serialize(new PositionRelationJudgment(candidate, proposal, Holder, true, "rectification", ["fin"],
                $"lire {end} au lieu de {prior}", $"le {ordinal} exercice", null, null, null, new(end, end), new(start, start),
                new(prior, prior), [new(1, Holder), new(candidate + 1, passage)], [new(1, Holder),
                    new(2, $"{Holder} a exercé comme directrice au Conseil fictif de {start} à {prior}.")]), JsonSerializerOptions.Web);
    });
}
