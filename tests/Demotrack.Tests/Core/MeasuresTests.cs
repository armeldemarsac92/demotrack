using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class MeasuresTests
{
    private static string Lines(int count) => string.Join('\n',
        Enumerable.Range(1, count).Select(i => $"{i};Alix;Fictive{i};P{i};Directrice;Service {i};2020-03-01"));

    [Fact]
    public async Task ATruncatedFileBlocksThePublicationAndTheReportNamesTheSource()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("stable", new(2026, 12, 1), Lines(20));
        await fixture.DeliverAsync("tronquée", new(2026, 12, 1), Lines(20));
        await fixture.BuildAsync();
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        await fixture.DeliverAsync("tronquée", new(2026, 12, 2), Lines(8));

        var report = "";
        var builder = new Builder(fixture.Database.Source, fixture.Files, fixture.Clock) { Report = text => report = text };
        var blocked = await Assert.ThrowsAsync<BuildBlockedException>(() => builder.RunAsync(default));

        Assert.Contains("La source tronquée passe de", blocked.Message);
        Assert.DoesNotContain("stable", blocked.Message);
        Assert.Contains("tronquée", report);
        Assert.Equal(["publié", "bloqué"], await fixture.ReadAsync<string>("SELECT state FROM core.build ORDER BY id"));

        // Publier quand même demande un motif, qui reste enregistré.
        await builder.RunAsync(default, "Fermeture de services confirmée par le producteur.");
        Assert.Contains("Fermeture de services confirmée", Assert.Single(
            await fixture.ReadAsync<string>("SELECT message FROM core.build WHERE state = 'publié'")));
    }

    // Le répertoire du lobbying nomme aussi des dirigeants : ses déclarants ne sont pas des employeurs déclarés.
    [Fact]
    public async Task ALobbyingDeclarantIsNotADeclaredEmployer()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("hatvp", new(2026, 12, 1), "1;Alix;Fictive;;Directrice;Employeur;2020-01-01");
        await fixture.DeliverAsync("lobbying", new(2026, 12, 1), "2;Camille;Inventée;;Directrice;Déclarant;2020-01-01");
        await fixture.ReadAsync<int>("UPDATE core.claim SET kind = 'direction' RETURNING 1");
        await fixture.BuildAsync();
        Assert.Equal(2, Assert.Single(await fixture.ReadAsync<long>("SELECT count(*) FROM live.episode WHERE kind = 'direction'")));
        Assert.Equal(1, Assert.Single(await fixture.ReadAsync<long>("SELECT (measures->>'employers')::bigint FROM core.build")));
    }

    // Seul l'annuaire compte, texte par texte. Un acte sur une autre fiche n'est pas relié.
    [Fact]
    public async Task ATextCitedByTheDirectoryIsJoinedWhenItsActIsOnTheSameCard()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("dila", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;Service A;2020");
        await fixture.DeliverAsync("jorf", new(2026, 12, 1), "3;Alix;Fictive;P1;Directrice;Service A;2020\n4;Paul;Test;P3;Chef;Service A;2020");
        await fixture.ReadAsync<int>("""
            UPDATE core.person_mention SET attributes = CASE WHEN source = 'jorf' THEN jsonb_build_object('texte', CASE given_names WHEN 'Alix' THEN 'T1' ELSE 'T2' END, 'textes_cités', 'T9')
                ELSE jsonb_build_object('textes_cités', CASE given_names WHEN 'Alix' THEN 'T1 T3' ELSE 'T2' END) END RETURNING 1
            """);
        await fixture.BuildAsync();
        Assert.Equal((3, 1), Assert.Single(await fixture.ReadAsync<(long, long)>("SELECT (measures->>'cited')::bigint, (measures->>'joined')::bigint FROM core.build")));
    }

    [Fact]
    public void APrecisionUnderTheThresholdBlocks()
    {
        var measures = new Measures(new Dictionary<string, long>(), 1, 1, 1, 1, new(0.979, 1, 1, []));
        Assert.Contains("précision", Assert.Single(measures.Problems(null)));
        Assert.Empty((measures with { Matching = new(0.98, 1, 1, []) }).Problems(null));
    }

    [Fact]
    public void TheReportFitsOnOneScreen()
    {
        var before = new Measures(Enumerable.Range(1, 40).ToDictionary(i => $"source-{i}", i => 1000L), 1, 1, 1, 1, new(0.99, 1, 1, []));
        var after = before with { Volumes = before.Volumes.ToDictionary(v => v.Key, v => v.Value + 1) };
        Assert.InRange(after.Report(before, TimeSpan.FromMinutes(3)).Split('\n').Length, 1, 24);
    }
}
