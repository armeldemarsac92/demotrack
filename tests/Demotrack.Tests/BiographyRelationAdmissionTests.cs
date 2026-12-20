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
