using Demotrack.Core.Api;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SearchTests
{
    private const string Content = """
        1;Jean-François;Fictif;P1;Directeur des archives;Service des essais (SDE);2020
        2;Jean;Exemple;P2;Chef;Université Paris 1;2019
        3;Anne;Ciotto;P3;Conseillère;Université Paris 8;2018
        4;Sam;Test;P4;Membre;Commission chargée de proposer un texte sur le projet de loi fictif;2018
        """;

    [Theory]
    [InlineData("Jean-Francois Fictif", "Jean-François Fictif")]
    [InlineData("fictif JEAN FRANCOIS", "Jean-François Fictif")]
    [InlineData("ciottto", "Anne Ciotto")]
    [InlineData("anne ciot", "Anne Ciotto")]
    [InlineData("directeur archives", "Jean-François Fictif")]
    public async Task APersonIsFoundDespiteAccentsAndTypos(string text, string name) => Assert.Equal(name, (await RunAsync(text)).First(f => f.Kind == "personne").Name);

    [Fact]
    public async Task ANumberTellsTwoOrganizationsApart() =>
        Assert.Equal(["Université Paris 8", "Université Paris 1"], (await RunAsync("universite paris 8")).Where(f => f.Kind == "organisme").Select(f => f.Name));

    [Fact]
    public async Task ALongLabelIsFoundByItsWords() =>
        Assert.Equal("Commission chargée de proposer un texte sur le projet de loi fictif", (await RunAsync("commission chargee de proposer un texte sur le projet de loi fictif"))[0].Name);

    [Theory]
    [InlineData("")]
    [InlineData("%_'")]
    [InlineData("zzzzzz")]
    public async Task NothingIsFoundForNothing(string text) => Assert.Empty(await RunAsync(text));

    private static async Task<Found[]> RunAsync(string text)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), Content);
        await fixture.BuildAsync();
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        return await Search.RunAsync(db, text, 10, default);
    }
}
