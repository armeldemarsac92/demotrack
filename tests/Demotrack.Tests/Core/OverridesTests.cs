using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class OverridesTests
{
    [Fact]
    public async Task AManualDecisionHoldsAcrossBuildsAndIsShownOnTheCard()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1),
            "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Alix;Fictive;;Chef;Service B;2019\n3;Jean;Exemple;;Chef;Service C;2018");
        var mentions = await fixture.ReadAsync<Guid>("SELECT id FROM core.person_mention ORDER BY record_key");

        await SaveAsync("réunir");
        await fixture.BuildAsync();
        Assert.Equal(["Alix Fictive 2 true", "Jean Exemple 1 false"], await CardsAsync());

        await SaveAsync("séparer");
        await fixture.BuildAsync();
        await fixture.BuildAsync();
        Assert.Equal(["Alix Fictive 1 true", "Alix Fictive 1 true", "Jean Exemple 1 false"], await CardsAsync());

        Task SaveAsync(string decision) => Overrides.SaveAsync(fixture.Database.Source, decision, mentions[0], mentions[1], "essai",
            "Homonymes confirmés.", fixture.Clock.Now, default);
        Task<string[]> CardsAsync() => fixture.ReadAsync<string>("""
            SELECT name || ' ' || (SELECT count(*) FROM live.person_member m WHERE m.person_id = p.id) || ' ' || overridden FROM live.person p ORDER BY 1
            """);
    }

    [Fact]
    public async Task AnUnknownMentionIsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Overrides.SaveAsync(fixture.Database.Source, "séparer", Guid.NewGuid(),
            Guid.NewGuid(), "essai", "motif", fixture.Clock.Now, default));
    }
}
