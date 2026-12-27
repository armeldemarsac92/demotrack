using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfDelegationsTests
{
    private const string Title = "Décision du 4 mai 2022 portant délégation de signature (direction du numérique)";

    // Des phrases réelles du Journal officiel, aux noms changés.
    [Theory]
    [InlineData("Délégation est donnée à M. Paul FICTIF, administrateur de l'Etat du 2e grade, sous-directeur des personnels, à l'effet de signer, au nom du ministre, tous actes.", "Paul FICTIF : sous-directeur des personnels")]
    [InlineData("En cas d'absence ou d'empêchement de M. Paul Fictif, chef de bureau, délégation est donnée à Mme Anne d'Essai, attachée, adjointe au chef de bureau.", "Paul Fictif : chef de bureau", "Anne d'Essai : adjointe au chef de bureau")]
    [InlineData("Délégation est donnée à MM. Paul FICTIF, chef de la mission des achats, et Jean ESSAI, adjoint au chef de la mission des achats, à l'effet de signer.", "Paul FICTIF : chef de la mission des achats", "Jean ESSAI : adjoint au chef de la mission des achats")]
    [InlineData("13. M. le colonel Paul Fictif, chef du bureau « ingénierie des processus », dans la limite des attributions du bureau.", "Paul Fictif : chef du bureau « ingénierie des processus »")]
    [InlineData("Délégation est donnée à M. FICTIF (Paul), administrateur civil, chef du service des formations, à l'effet de signer.", "Paul FICTIF : chef du service des formations")]
    [InlineData("En cas d'absence de Mme Anne Essai, directrice du personnel, de la modernisation et de l'administration, et de M. Paul Fictif, sous-directeur, délégation est donnée au suivant.",
        "Anne Essai : directrice du personnel, de la modernisation et de l'administration", "Paul Fictif : sous-directeur")]
    // Un grade n'est pas un poste, une qualité commune ne dit pas celui de chacun, un texte modifié cite ceux qu'il retire.
    [InlineData("Mme Anne Essai, adjointe administrative principale de deuxième classe ;")]
    [InlineData("M. Paul Fictif, directeur des services pénitentiaires ;")]
    [InlineData("Délégation est donnée à MM. Paul Fictif et Jean Essai, sous-directeurs, à l'effet de signer.")]
    [InlineData("Les mots : « M. Paul Fictif, chef du bureau A, » sont remplacés par les mots : « Mme Anne Essai, cheffe du bureau A, ».")]
    public void ADelegationSaysThePostOfEachPerson(string line, params string[] posts) => Assert.Equal(posts, Read(line).OfType<Claim>().Select(c => $"{c.Person!.GivenNames} {c.Person.FamilyName} : {c.Title}"));

    [Fact]
    public void ADelegationProvesAPresenceNotABeginning()
    {
        var claim = Assert.Single(Read("Délégation est donnée à M. Paul Fictif, chef de bureau, à compter du 1er mai 2022.", "M. Paul Fictif, chef de bureau, signe aussi les marchés.").OfType<Claim>());
        Assert.Equal(("fonction", "chef de bureau", null, null), (claim.Kind, claim.Title, claim.Starts, claim.Ends));
        Assert.Equal((JorfCited.Kind, "2022-05-04"), (claim.Attributes["mesure"], claim.Attributes["signé_le"]));
        Assert.Equal("direction du numérique", claim.Org!.Label);
    }

    [Theory]
    [InlineData("Décision du 4 mai 2022 portant délégation de signature (direction A ; sous-direction B)", "direction A")]
    [InlineData("Arrêté portant délégation de signature (direction des finances, des achats et des services)", "direction des finances, des achats et des services")]
    [InlineData("Arrêté portant délégation de signature (direction générale A, direction B - marchés publics)", "direction générale A")]
    [InlineData("Arrêté portant délégation de signature", null)]
    public void TheTitleNamesTheService(string title, string? service) => Assert.Equal(service, JorfDelegations.Service(title));

    private static Row[] Read(params string[] lines) => [.. JorfCited.ReadDelegations(new("JORFARTI1", "JORFTEXT1", Title, "ABCD2600000S", "2022-05-04", "2022-05-06", lines), lines, [])];
}
