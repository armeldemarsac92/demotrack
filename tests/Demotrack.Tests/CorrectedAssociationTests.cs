using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    [PostgreSqlFact]
    public Task CareerCorrectionPreservesCorroboratedOrganizationEvidence() => WithDatabase(async (database, db) =>
    {
        const string source = "career-fixture";
        const string siren = "123456782";
        var act = new BiographyOrganizationEvidence(Document("act", "https://example.test/act") with
        { Sha256 = new string('c', 64) }, "Page 1", "official-act")
        { Support = new("act-fixture", OrganizationSupportKind.EpisodeOrganization) };
        var registry = new BiographyOrganizationEvidence(Document("registry", "https://example.test/registry") with
        { Sha256 = new string('d', 64) }, "Ligne 1", "administrative")
        { Support = new("registry-fixture", OrganizationSupportKind.Identifier, siren) };
        var attestation = new BiographyOrganizationAttestation(siren, [act, registry]);
        Assert.True(attestation.IsEligible());

        var attested = false;
        var adapter = BiographyNotices.Ecologie with
        {
            Publication = new(source, "https://example.test/notices", BiographyEpisodeAnchor.CareerEntry),
            Corroborate = (facts, _, _, _) => Task.FromResult(facts.Select(fact =>
            {
                if (fact.Start != "2010" || fact.End != "2013")
                    return fact;
                attested = true;
                return fact with { Attestation = attestation };
            }).ToArray())
        };
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var clients = services.GetRequiredService<IHttpClientFactory>();

        var oldText = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2012.";
        await PublishAsync(Hash, oldText, "2012", 0);
        Assert.Equal("2012", await db.QuerySingleAsync<string>("SELECT to_char(effective_to,'YYYY') FROM read_model.position"));
        Assert.Empty(await db.QueryAsync<string>("SELECT url FROM read_model.biography_attachment"));

        var current = $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013. Pour le premier exercice, lire 2013 au lieu de 2012.";
        var judgment = new PositionRelationJudgment(1, 1, Holder, true, "rectification", ["fin"],
            "lire 2013 au lieu de 2012", "le premier exercice", null, null, null, new("2013", "2013"),
            new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, current)], [new(1, Holder), new(2, oldText)]);
        var answer = JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web);
        await PublishAsync(new string('b', 64), current, "2013", 1, answer, answer);

        Assert.True(attested);
        Assert.Equal("rectification", await db.QuerySingleAsync<string>("SELECT verdict FROM knowledge.position_relation"));
        Assert.Equal("2013", await db.QuerySingleAsync<string>("SELECT to_char(effective_to,'YYYY') FROM read_model.position"));
        Assert.Equal(new[] { act.Document.Url, registry.Document.Url }, await db.QueryAsync<string>("""
            SELECT a.url FROM read_model.biography_attachment a JOIN read_model.position p ON p.observation_id = a.role_observation_id
            ORDER BY a.url
            """));
        Assert.Equal(siren, await db.QuerySingleAsync<string>("SELECT siren FROM knowledge.organization_siren"));

        await new SnapshotStore(database).WithdrawAsync("act-fixture", "document", act.Document.Url, default);
        Assert.Equal(registry.Document.Url, await db.QuerySingleAsync<string>("SELECT url FROM read_model.biography_attachment"));
        Assert.Empty(await db.QueryAsync<string>("SELECT siren FROM knowledge.organization_siren"));
        Assert.Equal("2013", await db.QuerySingleAsync<string>("SELECT to_char(effective_to,'YYYY') FROM read_model.position"));

        async Task PublishAsync(string sha, string text, string end, int ordinal, params string[] relations)
        {
            Permit(settings, Reference, sha, ordinal, source);
            var notice = new BiographyCaptureNotice(Reference,
                Document(Reference, "https://example.test/notices/notice-exemple") with { Id = Reference + ":" + sha, Sha256 = sha },
                "2026-10-25", Holder, "Parcours professionnel", [Holder, text], [0, 1]);
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter, [notice], [], 1, sha,
                Acquired.AddMinutes(ordinal), default)).Outcome);
            using var provider = new HttpClient(new Replies([.. ExerciseReplies(notice, "2010", "2010", end, end), .. relations]));
            var result = await BiographyNotices.ResumeAsync(database, settings, adapter,
                new DocumentExtraction(database, new LunaResponses(provider, "test", "qualification", false)), default, clients, TimeProvider.System);
            Assert.Equal("accepted", result?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, source, result.Revision), default);
        }
    });
}
