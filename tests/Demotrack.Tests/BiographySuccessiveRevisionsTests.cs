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
    public Task SuccessiveCareerCorrectionsRequireEveryHistoricalPiece() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        await PublishExercise(database, settings, ("2010", "2012", Hash), 0);
        var original = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2012.";
        var firstHash = new string('b', 64);
        const string firstText = "Pour le premier exercice, lire 2013 au lieu de 2012.";
        var first = Judgment(firstText, "2012", "2013", [new(1, Holder), new(2, original)]);
        await StageCorrection(firstHash, firstText, 1);
        settings[BiographyCapture.Authorizations + ":1:Reference"] = "renewed-grant";
        await StageCorrection(firstHash, firstText, 1, renew: true);
        Assert.Equal("accepted", (await Resume(["", Serialize(first), Serialize(first)]))?.Outcome);

        var secondHash = new string('c', 64);
        const string secondText = "Pour le premier exercice, lire 2014 au lieu de 2013.";
        await StageCorrection(secondHash, secondText, 2);

        // The intermediate rectificatif is still transferable. Its isolated
        // passage cannot authorize the inherited title, employer or starting date.
        var originalGrant = BiographyCapture.Authorizations + ":0:MayPublish";
        settings[originalGrant] = "false";
        await Resume([""]);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_attempt a JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
            JOIN ingestion.document d ON d.id = b.input_document_id
            WHERE d.sha256 = @secondHash AND a.contract_version = 'position-relations-v1'
            """, new { secondHash }));

        settings[originalGrant] = "true";
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = @Source", new { Source }));
        var second = Judgment(secondText, "2013", "2014", [new(1, Holder), new(2, original), new(4, firstText)]);
        var result = await Resume([Serialize(second), Serialize(second)]);
        Assert.Equal("accepted", result?.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        Assert.Equal("2014-01-01", await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position"));

        // There remains one target exercise. Both comparisons depend on the
        // original document, the previous amendment and their own current notice.
        var dependencyHashes = await db.QueryAsync<string>("""
            SELECT evidence.sha256 FROM knowledge.document_analysis_dependency dep
            JOIN ingestion.document evidence ON evidence.id = dep.document_id
            JOIN knowledge.document_analysis_attempt a ON a.id = dep.attempt_id
            WHERE a.contract_version = 'position-relations-v1' AND EXISTS (
                SELECT FROM knowledge.document_analysis_binding b JOIN ingestion.document d ON d.id = b.input_document_id
                WHERE b.attempt_id = a.id AND d.sha256 = @secondHash)
            ORDER BY evidence.sha256
            """, new { secondHash });
        Assert.Equal(new[] { Hash, Hash, firstHash, firstHash, secondHash, secondHash }.Order(StringComparer.Ordinal), dependencyHashes);

        async Task StageCorrection(string sha, string text, int ordinal, bool renew = false)
        {
            if (!renew)
                Permit(settings, Reference, sha, ordinal, Source);
            var document = Document(Reference, Url) with { Id = Reference + ":" + sha, Sha256 = sha };
            var capture = new BiographyCaptureNotice(Reference, document, "2026-10-25", Holder,
                "Parcours professionnel", [Holder, text], [0, 1]);
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
                [capture], [], 1, sha, Acquired.AddMinutes(ordinal), default)).Outcome);
        }

        async Task<SnapshotResult?> Resume(string[] replies)
        {
            using var provider = new HttpClient(new Replies(replies));
            return await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
                new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default);
        }

        PositionRelationJudgment Judgment(string text, string former, string replacement, RawCitation[] support) =>
            new(1, null, Holder, true, "rectification", ["fin"], text, "Pour le premier exercice", null, null, null,
                new(replacement, replacement), new("2010", "2010"), new(former, former), [new(1, Holder), new(2, text)], support);

        static string Serialize(PositionRelationJudgment judgment) => JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web);
    });
}
