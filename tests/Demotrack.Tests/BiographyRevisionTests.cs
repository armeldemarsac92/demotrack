using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    [PostgreSqlFact]
    public Task CareerCorrectionUsesTheCitedEpisodeWithoutConfiguredKeys() => CheckCorrectionAsync(delayed: false);

    [PostgreSqlFact]
    public Task CareerCorrectionPrecedesDeliveryOfBothHistoricalEditions() => CheckCorrectionAsync(delayed: true);

    [PostgreSqlFact]
    public Task CareerUncertaintyRetainsBothExercisesAndDoesNotInventAReplacement() =>
        CheckCorrectionAsync(delayed: false, ambiguous: true);

    [PostgreSqlFact]
    public Task CareerCorrectionSurvivesWithdrawalOfTheIndependentExercise() =>
        CheckCorrectionAsync(delayed: false, withdrawIndependent: true);

    private static Task CheckCorrectionAsync(bool delayed, bool ambiguous = false, bool withdrawIndependent = false) => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        var first = await PublishExercise(database, settings, ("2010", "2012", Hash), 0);
        var otherHash = new string('b', 64);
        var other = await PublishExercise(database, settings, ("2020", "2022", otherHash), 1);
        if (!delayed)
        {
            await projection.ProjectAsync(first, default);
            await projection.ProjectAsync(other, default);
        }

        // This edition cannot supply a position on its own. Only the two
        // independent comparisons identify an exercise and the amended field.
        var text = ambiguous ? "L’exercice s’achève en 2013." : "Pour le premier exercice, lire 2013 au lieu de 2012.";
        var sha = new string('c', 64);
        Permit(settings, Reference, sha, 2, Source);
        var document = Document(Reference, Url) with { Id = Reference + ":" + sha, Sha256 = sha };
        var current = new BiographyCaptureNotice(Reference, document, "2026-10-25", Holder,
            "Parcours professionnel", [Holder, text], [0, 1]);
        var oldText = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2012.";
        var support = new[] { new RawCitation(1, Holder), new RawCitation(2, oldText) };
        var answer = new PositionRelationJudgment(1, null, Holder, true, "rectification", ["fin"],
            "lire 2013 au lieu de 2012", "le premier exercice", null, null, null, new("2013", "2013"),
            new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, text)], support);
        if (ambiguous)
            answer = answer with { Verdict = "incertitude", Portee = [], Fin = null, Lien = null, Renvoi = null };
        var independent = ambiguous ? answer : answer with { Lien = text, Renvoi = "Pour le premier exercice" };
        var otherJudgment = new PositionRelationJudgment(2, null, Holder, true, "incertitude", [],
            null, null, null, null, null, null, null, null, [new(1, Holder), new(2, text)],
            [new(1, Holder), new(2, $"{Holder} a exercé comme directrice au Conseil fictif de 2020 à 2022.")]);
        string Both(PositionRelationJudgment firstReading) =>
            JsonSerializer.Serialize(firstReading, JsonSerializerOptions.Web) + "\n" + JsonSerializer.Serialize(otherJudgment, JsonSerializerOptions.Web);
        Assert.Empty(settings.GetSection("Canonical:PositionCorrections").GetChildren());
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie, [current], [], 1, sha,
            Acquired.AddMinutes(2), default);
        var result = await ResumeWithRepliesAsync(database, settings, BiographyNotices.Ecologie,
            ["", Both(answer), Both(independent)]);
        Assert.Equal("accepted", result?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        if (delayed)
        {
            await projection.ProjectAsync(other, default);
            await projection.ProjectAsync(first, default);
        }
        var expectedEnd = ambiguous ? "2012" : "2013";
        Assert.Equal([expectedEnd + "-01-01", "2022-01-01"], await db.QueryAsync<string>(
            "SELECT effective_to::text FROM read_model.position ORDER BY effective_from"));
        var person = await db.ExecuteScalarAsync<Guid>("SELECT DISTINCT person_id FROM read_model.position");
        var expected = CanonicalReads.Reference("position", Source, ambiguous ? first.Revision : result.Revision,
            ExerciseKey("2010", expectedEnd));
        var otherProof = CanonicalReads.Reference("position", Source, other.Revision, ExerciseKey("2020", "2022"));
        var attempts = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_attempt a JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
            JOIN ingestion.document d ON d.id = b.input_document_id
            WHERE d.sha256 = @sha AND a.contract_version = 'position-relations-v1' AND a.status = 'response_received'
            """, new { sha }));
        Assert.Equal(ambiguous ? "incertitude" : "rectification", await db.QuerySingleAsync<string>("""
            SELECT verdict FROM knowledge.position_relation r JOIN ingestion.document d ON d.id = r.document_id
            WHERE d.sha256 = @sha AND candidate = 1 AND verdict IS NOT NULL
            """, new { sha }));
        await using var api = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        await CheckPublicAsync();
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        var replay = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", replay?.Outcome);
        Assert.Equal(attempts, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.True(await projection.RebuildAsync(Source, default));
        await CheckPublicAsync();
        if (ambiguous)
            return;

        if (withdrawIndependent)
        {
            await new SnapshotStore(database).WithdrawAsync(Source, "document", otherHash, default);
            Assert.True(await projection.RebuildAsync(Source, default));
            Assert.Equal("2013-01-01", await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position"));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + otherProof)).StatusCode);
            var proof = await http.GetFromJsonAsync<JsonElement>("/api/canonical/sources/" + expected);
            Assert.Equal(sha, proof.GetProperty("sha256").GetString());
            Assert.Equal(Hash, proof.GetProperty("correctionHistory")[0].GetProperty("sha256").GetString());
            var parties = (await db.QueryAsync<(string Kind, string ExternalId, long Revision)>("""
                SELECT kind, external_id, revision FROM read_model.projected_identity
                WHERE source = @Source ORDER BY kind
                """, new { Source })).ToArray();
            Assert.Equal(["organization", "person"], parties.Select(p => p.Kind));
            await AssertPublishedProofAsync(http, CanonicalReads.Reference(parties[0].Kind, Source,
                parties[0].Revision, parties[0].ExternalId), Hash, "Parcours professionnel, élément 1");
            await AssertPublishedProofAsync(http, CanonicalReads.Reference(parties[1].Kind, Source,
                parties[1].Revision, parties[1].ExternalId), sha, "Titre de la notice");
            return;
        }

        // Both editions support the new exercise. Withdrawing either of them
        // hides that exercise and keeps the separate 2020–2022 proof.
        await new SnapshotStore(database).WithdrawAsync(Source, "document", delayed ? sha : Hash, default);
        Assert.True(await projection.RebuildAsync(Source, default));
        Assert.Equal("2022-01-01", await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + expected)).StatusCode);
        await AssertPublishedProofAsync(http, otherProof, otherHash, "Parcours professionnel, élément 1");
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_attempt a JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
            JOIN ingestion.document d ON d.id = b.input_document_id
            WHERE d.sha256 = @sha AND a.contract_version = 'position-relations-v1'
              AND (a.response_json IS NOT NULL OR a.request_json IS NOT NULL OR a.anchored_facts IS NOT NULL)
            """, new { sha }));

        async Task CheckPublicAsync()
        {
            var timeline = (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/chronology"))
                .GetProperty("items").EnumerateArray().OrderBy(p => p.GetProperty("effectiveFrom").GetString()).ToArray();
            Assert.Equal(new[] { expected, otherProof }, timeline.Select(r => r.GetProperty("sourceReference").GetString()));
            var legacy = (await http.GetFromJsonAsync<JsonElement>($"/api/persons/{person}")).GetProperty("positions").EnumerateArray();
            Assert.Equal(new[] { expectedEnd, "2022" }, legacy.Select(p => p.GetProperty("endDate").GetString()).Order());
            await AssertPublishedProofAsync(http, otherProof, otherHash, "Parcours professionnel, élément 1");
            var proof = await http.GetFromJsonAsync<JsonElement>("/api/canonical/sources/" + expected);
            Assert.Equal(ambiguous ? Hash : sha, proof.GetProperty("sha256").GetString());
            if (ambiguous)
                return;
            var earlier = Assert.Single(proof.GetProperty("correctionHistory").EnumerateArray());
            Assert.Equal(Hash, earlier.GetProperty("sha256").GetString());
            Assert.Equal("fin", Assert.Single(earlier.GetProperty("correctedFields").EnumerateArray()).GetString());
            var edge = await db.QuerySingleAsync<long>("""
                SELECT e.edge_id FROM read_model.position p JOIN read_model.graph_edge e USING(observation_id)
                WHERE p.effective_from = DATE '2010-01-01' AND e.fact_kind = 'position'
                """);
            var graph = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/edges/{edge}/evidence?rootId={person}");
            Assert.Equal(Hash, graph.GetProperty("proof").GetProperty("correctionHistory")[0].GetProperty("sha256").GetString());
        }
    });
}
