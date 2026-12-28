using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class CardAddressesTests
{
    private static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:000000000000}");
    private static readonly Yesterday Nothing = new(Members(), new Dictionary<Guid, Guid>());
    private static ILookup<Guid, Guid> Members(params (Guid Mention, Guid Card)[] members) => members.ToLookup(m => m.Mention, m => m.Card);

    private static Yesterday Next(IReadOnlyList<Guid[]> cards, (Guid[] Ids, (Guid Old, Guid Card)[] Redirects) result) => new(
        Members([.. cards.SelectMany((card, i) => card.Select(m => (m, result.Ids[i])))]),
        result.Redirects.ToDictionary(r => r.Old, r => r.Card));

    [Fact]
    public void AfterAMergeTheOldAddressLeadsToTheNewCardAndKeepsDoingSo()
    {
        Guid[][] apart = [[Id(1), Id(2)], [Id(3)]];
        var first = Addresses.Assign(apart, Nothing);
        Guid[][] merged = [[Id(1), Id(2), Id(3)]];
        var second = Addresses.Assign(merged, Next(apart, first));
        Assert.Equal(first.Ids[0], second.Ids[0]);
        Assert.Equal([(first.Ids[1], first.Ids[0])], second.Redirects);

        var third = Addresses.Assign(merged, Next(merged, second));
        Assert.Equal(second.Ids, third.Ids);
        Assert.Equal(second.Redirects, third.Redirects);
    }

    [Fact]
    public void AfterASplitTheLargestPartKeepsTheAddressAndTheOtherGetsANewOne()
    {
        Guid[][] whole = [[Id(1), Id(2), Id(3)]];
        var first = Addresses.Assign(whole, Nothing);
        var second = Addresses.Assign([[Id(1)], [Id(2), Id(3)]], Next(whole, first));
        Assert.Equal(first.Ids[0], second.Ids[1]);
        Assert.NotEqual(first.Ids[0], second.Ids[0]);
        Assert.Empty(second.Redirects);
    }

    [Fact]
    public void AtEqualSharesTheSmallestAddressWinsWhateverTheOrder()
    {
        var yesterday = new Yesterday(Members((Id(1), Id(92)), (Id(2), Id(91))), new Dictionary<Guid, Guid>());
        Assert.Equal([Id(91)], Addresses.Assign([[Id(1), Id(2)]], yesterday).Ids);
        Assert.Equal([Id(91)], Addresses.Assign([[Id(2), Id(1)]], yesterday).Ids);
    }

    // Deux dates de naissance déclarées se contredisent : la même déclaration est sur deux fiches.
    [Fact]
    public void TwoCardsThatShareARereadKeyBothKeepTheirAddress()
    {
        var yesterday = new Yesterday(Members((Id(1), Id(91)), (Id(1), Id(92)), (Id(2), Id(91)), (Id(2), Id(92))), new Dictionary<Guid, Guid>());
        Assert.Equal([Id(91), Id(92)], Addresses.Assign([[Id(1)], [Id(2)]], yesterday).Ids.Order());
    }

    [Fact]
    public async Task TwoBuildsInARowAreIdenticalAddressesIncluded()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;;Chef;Service B;2019");
        await fixture.BuildAsync();
        var first = await fixture.DumpAsync("live");
        await fixture.BuildAsync();
        Assert.NotEmpty(first);
        Assert.Equal(first, await fixture.DumpAsync("live"));
    }

    [Fact]
    public async Task ANewReaderVersionKeepsEveryAddress()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string content = "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;;Chef;Service B;2019";
        const string cards = "SELECT name || ' ' || id FROM live.person UNION ALL SELECT name || ' ' || id FROM live.org ORDER BY 1";
        const string mentions = "SELECT mention_id::text FROM live.person_member UNION ALL SELECT mention_id::text FROM live.org_member ORDER BY 1";
        await fixture.DeliverAsync("essai", new(2026, 12, 1), content);
        await fixture.BuildAsync();
        var (before, read) = (await fixture.ReadAsync<string>(cards), await fixture.ReadAsync<string>(mentions));

        await fixture.ReadAsync(new FakeSource("essai") { Version = 2, Added = "grade" });
        await fixture.BuildAsync();
        Assert.Empty(read.Intersect(await fixture.ReadAsync<string>(mentions)));
        Assert.Equal(before, await fixture.ReadAsync<string>(cards));
    }
}
