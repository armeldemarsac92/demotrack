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
        Assert.Equal(sector, Sectors.Read(Assert.Single(Build(Cited("Exemple"), Answer("111111118", nature))))?.Name);

    [Fact]
    public void AServiceOfTheDirectoryIsPublicAndEstablished() =>
        Assert.True(Sectors.Read(Assert.Single(Build(Cited("Service exemple") with { Kind = "service", Identifiers = [new("dila", "a")] }))) is { Name: "public", Established: true, Proof: not null });

    // Des entreprises s'appellent « Ministère » ou « Retraite » : leur secteur ne dit rien de l'organisme cité.
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("inconnu", null, false)]
    [InlineData("public", "public", false)]
    [InlineData("privé", "privé", true)]
    public void NamesakesOnlyConfirmWhatTheNameSays(string? answer, string? sector, bool proved)
    {
        var (first, second) = (Answer("111111118", "5710"), Answer("222222226", "5499"));
        var card = Assert.Single(Build(Cited("Exemple") with { Sendable = true }, first, second));
        Assert.Null(Sectors.Read(card));
        var read = Sectors.Read(card, new Dictionary<string, string?> { [Sectors.Ask(card)!.Sha256] = answer });
        Assert.Equal((sector, proved), (read?.Name, read?.Proof is not null));
        Assert.NotEqual(true, read?.Established);
        if (proved)
            Assert.Contains(read!.Proof!.Value, new[] { first.Id, second.Id });
    }

    // Un secteur déduit du nom n'a pas de pièce, et le dit.
    [Fact]
    public void ASectorReadFromTheNameSaysSo()
    {
        var card = Assert.Single(Build(Cited("Comité exemple") with { Sendable = true }));
        Assert.Null(Sectors.Read(card, new Dictionary<string, string?>()));
        Assert.Equal(new("associatif", false, "déduit du nom par un modèle de langage", null), Sectors.Read(card, new Dictionary<string, string?> { [Sectors.Ask(card)!.Sha256] = "associatif" }));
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
