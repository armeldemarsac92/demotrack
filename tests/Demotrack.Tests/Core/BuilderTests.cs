using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Llm;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class BuilderTests
{
    private const string One = "1;Alix;Fictive;P1;Directrice;Service A;2020-03-01";
    private const string Two = One + "\n2;Jean;Exemple;;Chef de bureau;Service B;2019";

    [Fact]
    public async Task ABuildInterruptedHalfwayLeavesTheOldVersionOnline()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), One);
        await fixture.BuildAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 8), Two);

        await Assert.ThrowsAsync<OperationCanceledException>(() => new Builder(fixture.Database.Source, fixture.Files, fixture.Clock)
        {
            Step = step => { if (step == "organismes") throw new OperationCanceledException("Coupure à mi-chemin."); }
        }.RunAsync(default));

        Assert.Equal(["Alix Fictive"], await fixture.ReadAsync<string>("SELECT name FROM live.person"));
        Assert.Equal(["publié", "échoué"], await fixture.ReadAsync<string>("SELECT state FROM core.build ORDER BY id"));
        // Le calcul suivant repart normalement.
        await fixture.BuildAsync();
        Assert.Equal(["Alix Fictive", "Jean Exemple"], await fixture.ReadAsync<string>("SELECT name FROM live.person ORDER BY 1"));
    }

    [Fact]
    public async Task ASecondBuildStopsWithAClearMessage()
    {
        await using var fixture = await Fixture.CreateAsync();
        string? message = null;
        await new Builder(fixture.Database.Source, fixture.Files, fixture.Clock)
        {
            Step = step =>
            {
                if (step == "personnes")
                    message = Assert.Throws<BuildInProgressException>(() =>
                        new Builder(fixture.Database.Source, fixture.Files, fixture.Clock).RunAsync(default).GetAwaiter().GetResult()).Message;
            }
        }.RunAsync(default);
        Assert.Equal("Un calcul est déjà en cours. Attendre sa fin avant d'en lancer un autre.", message);
        Assert.Equal(["publié"], await fixture.ReadAsync<string>("SELECT state FROM core.build"));
    }

    [Fact]
    public async Task ThePreviousVersionComesBackInOneCommand()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), One);
        await fixture.BuildAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 8), Two);
        await fixture.BuildAsync();

        var builder = new Builder(fixture.Database.Source, fixture.Files, fixture.Clock);
        await builder.RestoreAsync(default);
        Assert.Equal(new[] { 1 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.person"));
        Assert.Equal(["publié", "précédent"], await fixture.ReadAsync<string>("SELECT state FROM core.build ORDER BY id"));
        await builder.RestoreAsync(default);
        Assert.Equal(new[] { 2 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.person"));

        // Retour au premier, troisième calcul, retour : c'est de nouveau le premier qui est en ligne.
        await builder.RestoreAsync(default);
        await fixture.BuildAsync();
        await builder.RestoreAsync(default);
        Assert.Equal(["publié", "remplacé", "précédent"], await fixture.ReadAsync<string>("SELECT state FROM core.build ORDER BY id"));
    }

    // Deux fiches réunies n'en font plus qu'une : l'adresse perdue y renvoie.
    [Fact]
    public async Task ACardThatDisappearsSendsItsOldAddressToTheOther()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), Two);
        await fixture.BuildAsync();
        var people = await fixture.ReadAsync<Guid>("SELECT id FROM core.person_mention ORDER BY id");
        var organizations = await fixture.ReadAsync<Guid>("SELECT id FROM core.org_mention ORDER BY id");
        foreach (var pair in new[] { people, organizations })
            await Overrides.SaveAsync(fixture.Database.Source, "réunir", pair.First(), pair.Last(), "essai", "Même fiche.", fixture.Clock.Now, default);
        await fixture.BuildAsync();
        Assert.Equal(new[] { 1 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.person_redirect r JOIN live.person p ON p.id = r.person_id"));
        Assert.Equal(new[] { 1 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.org_redirect r JOIN live.org o ON o.id = r.org_id"));
    }

    // Une connexion rendue au réservoir garde sa session : le verrou doit être rendu avant elle.
    [Fact]
    public async Task ASecondProgramCanStartAsSoonAsTheFirstIsDone()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var other = fixture.Database.Open();
        await fixture.BuildAsync();
        await new Builder(other, fixture.Files, fixture.Clock).RunAsync(default);
        await new Builder(fixture.Database.Source, fixture.Files, fixture.Clock).RestoreAsync(default);

        var provider = new BatchesTests.FakeProvider();
        await new Batches(other, provider, fixture.Clock).AskAsync([], default);
        await new Batches(fixture.Database.Source, provider, fixture.Clock).AskAsync([], default);
    }
}
