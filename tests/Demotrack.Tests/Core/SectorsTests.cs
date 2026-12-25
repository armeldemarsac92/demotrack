using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SectorsTests
{
    [Theory]
    [InlineData("7344", "public")]        // Établissement public administratif.
    [InlineData("4110", "public")]        // Établissement public industriel et commercial.
    [InlineData("5710", "privé")]
    [InlineData("9220", "associatif")]
    [InlineData("8210", "associatif")]    // Mutuelle.
    [InlineData("9150", "privé")]         // Association syndicale de propriétaires.
    [InlineData("3205", "international")]
    [InlineData("8110", null)]            // Régime général de la Sécurité sociale : la forme ne suffit pas.
    public void TheLegalFormGivesTheSector(string nature, string? sector) =>
        Assert.Equal(sector, Sectors.Read(Assert.Single(Build(Cited("Exemple"), Answer("111111118", nature)))).Sector);

    [Fact]
    public void AServiceOfTheDirectoryIsPublicAndEstablished() =>
        Assert.Equal(("public", true), Sectors.Read(Assert.Single(Build(Cited("Service exemple") with { Kind = "service", Identifiers = [new("dila", "a")] }))));

    [Fact]
    public void CandidatesOfOneSectorGiveItWithoutChoosing()
    {
        Assert.Equal(("privé", false), Sectors.Read(Assert.Single(Build(Cited("Exemple"), Answer("111111118", "5710"), Answer("222222226", "5499")))));
        Assert.Null(Sectors.Read(Assert.Single(Build(Cited("Exemple"), Answer("111111118", "5710"), Answer("222222226", "9220")))).Sector);
    }

    [Fact]
    public void OnlyAPermittedNameWithoutThePersonIsClassified()
    {
        Assert.Equal("Comité exemple", Sectors.Ask(Assert.Single(Build(Cited("Comité exemple") with { Sendable = true, Citing = ["Durand"] })))!.Input);
        Assert.Null(Sectors.Ask(Assert.Single(Build(Cited("Cabinet Durand") with { Sendable = true, Citing = ["DURAND"] }))));
        Assert.Null(Sectors.Ask(Assert.Single(Build(Cited("Comité exemple")))));
        Assert.Null(Sectors.Valid("inconnu"));
        Assert.Equal("privé", Sectors.Valid("privé"));
    }

    private static OrganizationCard[] Build(params Organization[] mentions) => Organizations.Build(mentions, new([], []));

    private static Organization Cited(string label) => new(Guid.NewGuid(), "source", label, label, null, [], new Dictionary<string, string>());

    private static Organization Answer(string siren, string nature) => Cited("EXEMPLE") with
    {
        Identifiers = [new("siren", siren)], Attributes = new Dictionary<string, string> { [Organizations.Asked] = "exemple", ["nature_juridique"] = nature }
    };
}
