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
    private const string Revised = "Rectificatif. La mention de Atelier des Rivages est erronée. Camille Robin, directrice de Société Exemple.";

    [PostgreSqlFact]
    public Task CorrectionRetiresTheOldEmployerAndKeepsItsEvidence() => CheckCorrectionAsync(false);

    [PostgreSqlFact]
    public Task LateDeliveryOfOriginalDoesNotRestoreTheWrongEmployer() => CheckCorrectionAsync(true);

    private static Task CheckCorrectionAsync(bool reversed) => WithDatabase(async (dataSource, db) =>
    {
        await DatedMandateTests.PublishCareerPlanAsync(dataSource, db);
        await new SnapshotStore(dataSource).WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var editions = reversed ? new[] { Revised, Original } : [Original, Revised];
        var answers = editions.SelectMany(Reading).ToList();
        var correction = new PositionRelationJudgment(1, 1, Holder, true, "rectification", ["organisme"],
            "Rectificatif", "Atelier des Rivages", null, "Société Exemple", null, null, null, null, [new(1, Revised)], [new(1, Original)]);
        var undecided = new PositionRelationJudgment(1, null, Holder, false, "incertitude", [],
            null, null, null, null, null, null, null, null, [], []);
        foreach (var edition in editions.OrderBy(DocumentExtraction.Digest, StringComparer.Ordinal))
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
            var grant = ProfessionalPublication.Authorizations + (text == Original ? ":0:" : ":1:");
            config[grant + "Id"] = Source + ":etude";
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "Destination"] = luna.Destination;
            var document = new SourceDocument("edition", "France Invest", "Études", "etude",
                "https://www.franceinvest.eu/etude.pdf#page=1", "Étude", "2026-03-20T00:00:00Z", "2026-03-18", "étude.pdf", "Test", digest);
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, Source, new(document, [text], ["Page 1"], []), default));
            var admitted = await ProfessionalPublication.ResumeAsync(services, Source, default);
            Assert.Equal("accepted", admitted?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(admitted!.BatchId!.Value, Source, admitted.Revision), default);
            if (text == editions[0])
                Assert.Equal(reversed ? 0 : 2, await db.ExecuteScalarAsync<int>(career));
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
        Assert.Equal(10, reply.Calls);
    });

    private static string[] Reading(string text)
    {
        var organization = text == Original ? "Atelier des Rivages" : "Société Exemple";
        return [
            JsonSerializer.Serialize(new RawFact("attribution", [new(1, text)])),
            JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", Holder, "directrice", organization), JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new DecisionReview(Holder, "confirmed", [new(1, text)], 1,
                Objet: "directrice", Portee: organization, Prenom: "Camille", Nom: "Robin"), JsonSerializerOptions.Web)
        ];
    }
}
