using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class EntreprisesTests
{
    private static readonly Entreprises Source = new();
    private static readonly Overrides None = new([], []);

    // Réponse réelle à « citivia » : cinq unités, dont deux portent exactement ce nom.
    [Fact]
    public void OnlyTheCompaniesOfThatExactNameAreKept()
    {
        var found = Read("citivia");
        Assert.Equal(["CITIVIA SEM", "CITIVIA SPL"], found.Select(m => m.Label).Order());
        Assert.All(found, m => Assert.Equal(("siren", "MULHOUSE"), (Assert.Single(m.Identifiers).Authority, m.Attributes["commune"])));
        Assert.Equal(2, Read("citivia|mulhouse").Length);
        Assert.Empty(Read("citivia|colmar"));
        Assert.Empty(Read("citivia amenagement"));
    }

    // Plus de vingt-cinq réponses : un organisme public ouvert, seul de ce nom, suffit. Une société, non.
    [Theory]
    [InlineData("7383", "C", false)]
    [InlineData("7383", "A", true)]
    [InlineData("5710", "C", true)]
    public void APublicBodyAloneWithItsNameIsNotAPartialAnswer(string nature, string other, bool partial)
    {
        var json = $$"""
            {"total_results":90,"results":[{"siren":"111111118","nom_complet":"UNIVERSITE DE L'ESSAI","nature_juridique":"{{nature}}","statut_diffusion":"O","etat_administratif":"A","siege":{} },
            {"siren":"222222226","nom_complet":"UNIVERSITE DE L'ESSAI","nature_juridique":"9220","statut_diffusion":"O","etat_administratif":"{{other}}","siege":{} }]}
            """;
        var found = Source.Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), new("universite essai", "", default)).Cast<OrgMention>().ToArray();
        Assert.Equal([partial, partial], found.Select(m => m.Attributes.ContainsKey(Organizations.Partial)));
    }

    [Fact]
    public async Task AKnownNameIsNeverAskedAgain()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string list = "https://exemple.test/liste";
        var url = Assert.Single(Source.Lookups(["SEM Citivia", "CITIVIA"])).Url;
        fixture.Web.Pages[list] = "1;Camille;Exemple;;Membre;SEM Citivia;2020";
        fixture.Web.Pages[url] = System.Text.Encoding.UTF8.GetString(Extrait.Bytes("entreprises.json"));
        var declarations = new FakeSource("essai", new RemoteFile("liste", list));
        await fixture.FetchAsync(true, declarations);
        await new Reader(fixture.Database.Source, fixture.Files).RunAsync([declarations], default);

        Assert.Equal(new("entreprises", 1, 0, null), Assert.Single(await fixture.FetchAsync(true, Source)));
        Assert.Equal(new("entreprises", 0, 0, null), Assert.Single(await fixture.FetchAsync(true, Source)));
        Assert.Single(fixture.Web.Requests, url);
    }

    [Fact]
    public void TheOnlyCompanyOfThatNameGivesItsNumberAndTheLabelStays()
    {
        var card = Assert.Single(Build(Label("SAS Exemple Conseil"), Label("Exemple conseil"), Answer("exemple conseil", "111111118", "5710")));
        Assert.Equal(("Exemple conseil", "111111118", true), (card.Name, card.Siren, card.Identified));
        Assert.Contains(card.Members, m => m.Mention.Identifiers.Length == 0 && !m.Established);
        Assert.Equal(new Lookup(2, 0, 0), OrganizationCard.Count([card]));
    }

    [Theory]
    [InlineData("SCI Exemple", "5710", false, 0, 1)]
    [InlineData("SAS Exemple", "5710", true, 1, 0)]
    public void AnotherLegalFormOrAnUnseenListProvesNothing(string label, string nature, bool partial, int ambiguous, int unknown)
    {
        var card = Assert.Single(Build(Label(label), Answer("exemple", "111111118", nature, partial)));
        Assert.Null(card.Siren);
        Assert.Equal(new Lookup(0, ambiguous, unknown), OrganizationCard.Count([card]));
    }

    // « Bioforce » : administrateur à partir de 2019. La seule société de ce nom, à Colmar, a fermé en 1985.
    [Theory]
    [InlineData("2019-08-01", null)]
    [InlineData("1984-01-01", "917120859")]
    public void ACompanyClosedBeforeTheFunctionBeganIsNotTheOne(string held, string? siren)
    {
        var answer = Answer("bioforce", "917120859", "5499");
        answer = answer with { Attributes = new Dictionary<string, string>(answer.Attributes) { [Organizations.Closed] = "1985-02-15" } };
        Assert.Equal(siren, Assert.Single(Build(Label("Bioforce") with { Held = DateOnly.Parse(held) }, answer)).Siren);
    }

    // Un acte écrit « mission économique » pour un service. Une société porte ce nom, mais un acte lui aurait mis une majuscule (#824).
    // Une déclaration, elle, est souvent tapée sans majuscule.
    [Theory]
    [InlineData("mission économique", false, "5710", null)]
    [InlineData("Mission économique", false, "5710", "111111118")]
    [InlineData("sas mission économique", false, "5710", "111111118")]
    [InlineData("mission économique", true, "5710", "111111118")]
    [InlineData("mission économique", false, "7389", "111111118")]
    public void ACommonNounInAnActIsNotTheCompanyOfThatName(string label, bool declared, string nature, string? siren) =>
        Assert.Equal(siren, Assert.Single(Build(Label(label) with { Citing = declared ? ["Fictive"] : null }, Answer("mission economique", "111111118", nature))).Siren);

    [Fact]
    public void TwoCompaniesOfTheSameNameAreAmbiguous()
    {
        var cards = Build(Label("Exemple"), Answer("exemple", "111111118", "5710"), Answer("exemple", "222222226", "5499"));
        Assert.Equal(new Lookup(0, 1, 0), OrganizationCard.Count(cards));
        Assert.False(Assert.Single(cards).Identified);
    }

    [Fact]
    public void TwoNamesOfOneCompanyMeetAndADirectoryServiceKeepsItsOwnCard()
    {
        var service = Label("Service Exemple") with { Identifiers = [new("dila", "a"), new("siren", "111111118")] };
        var cards = Build(service, Label("ABC"), Label("Agence du bel exemple"), Answer("abc", "111111118", "7389"), Answer("agence bel exemple", "111111118", "7389"));
        Assert.Equal(2, cards.Length);
        Assert.All(cards, c => Assert.Equal("111111118", c.Siren));
    }

    private static OrgMention[] Read(string asked) =>
        [.. Source.Read(new MemoryStream(Extrait.Bytes("entreprises.json")), new(asked, "", default)).Cast<OrgMention>()];

    private static OrganizationCard[] Build(params Organization[] mentions) => Organizations.Build(mentions, None);

    private static Organization Label(string label) => new(Guid.NewGuid(), "source", label, label, null, [], new Dictionary<string, string>());

    private static Organization Answer(string asked, string siren, string nature, bool partial = false)
    {
        var attributes = new Dictionary<string, string> { [Organizations.Asked] = asked, ["nature_juridique"] = nature };
        if (partial)
            attributes[Organizations.Partial] = "oui";
        return Label(asked.ToUpperInvariant()) with { Identifiers = [new("siren", siren)], Attributes = attributes };
    }
}
