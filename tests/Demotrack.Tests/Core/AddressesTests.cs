using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Les formes viennent du Journal officiel. Les noms et les adresses sont inventés.
public sealed class AddressesTests
{
    [Theory]
    [InlineData("Licence n° 962 : Fictif (Paul), 10 bis, avenue de l'Essai, 91270 Ville-sur-Seine ;", "Licence n° 962 : Fictif (Paul) ;")]
    [InlineData("M. Fictif (Paul), demeurant à Essai-les-Bains (Ain), est nommé jusqu'au 20 mars", "M. Fictif (Paul), est nommé jusqu'au 20 mars")]
    [InlineData("M. Paul Fictif, domicilié à Essai (78), 14, rue de l'Abreuvoir, pour un mandat", "M. Paul Fictif, pour un mandat")]
    [InlineData("M. Paul FICTIF, demeurant au 10, boulevard Essai, 92200 Ville-sur-Seine, est le représentant", "M. Paul FICTIF, est le représentant")]
    [InlineData("Les experts dont les noms suivent : Fictif (Paul), 84700 Essai.", "Les experts dont les noms suivent : Fictif (Paul).")]
    [InlineData("Mutuelles de l'Essai, 160, rue H.-Fictif, 72031 LE MANS CEDEX 9, en remplacement de Mme Essai", "Mutuelles de l'Essai, en remplacement de Mme Essai")]
    [InlineData("M. Fictif (Paul), 11 Place Saint Essai ;", "M. Fictif (Paul) ;")]
    [InlineData("Mme Fictive (Alix), Association de l'Essai, 83-85 Boulevard Essai ;", "Mme Fictive (Alix), Association de l'Essai ;")]
    [InlineData("M. Fictif (Paul), L'Essai - 01590 Ville ;", "M. Fictif (Paul) ;")]
    [InlineData("M. Fictif (Paul), chemin du Val-Essai. 27000 Ville.", "M. Fictif (Paul).")]
    [InlineData("M. Fictif (Paul). 29300 Ville.", "M. Fictif (Paul).")]
    [InlineData("exerce 9, rue Essai à compter du 1er avril 2013", "exerce à compter du 1er avril 2013")]
    public void AnAddressLeavesTheExcerpt(string written, string kept) => Assert.Equal(kept, Addresses.Without(written));

    // Ce que le modèle a lu dans la ligne : la qualité, le lieu, la fonction précédente.
    [Theory]
    [InlineData("Le Grand Essai, 86600 Ville-sur-Vonne", null)]
    [InlineData("86600 Ville-sur-Vonne", null)]
    [InlineData("182, rue de l'Essai", null)]
    [InlineData("directrice de l'Institut de l'essai, 12, rue Fictive, 75012 Paris", null)]
    [InlineData("professeur au collège de l'Essai", "professeur au collège de l'Essai")]
    [InlineData(null, null)]
    public void AValueWithAnAddressIsLeftOut(string? read, string? kept) => Assert.Equal(kept, Addresses.Free(read));

    [Theory]
    [InlineData("6, hameau de l'Essai", null)]
    [InlineData("mission de réalisation du 12, rue de l'Essai", "mission de réalisation du 12, rue de l'Essai")]
    public void AnAddressAloneIsNoOrganisation(string read, string? kept) => Assert.Equal(kept, Addresses.Named(read));

    [Theory]
    [InlineData("1208 Villa (Paul), médecine générale à Nancy")]
    [InlineData("Mme Fictive, attachée principale, demeurant suppléante")]
    [InlineData("3631 Mme Demeurant (Alix), médecine générale à Nancy")]
    [InlineData("Fictif (Paul), AG 09344 Q.")]
    [InlineData("1207 Fictif (Paul), 1208 Villa (Alix), 1209 Place (Jean) ;")]
    [InlineData("nommé pour 3 ans à la route de l'Essai, le 12 mars 2020")]
    [InlineData("domicilié en cette qualité audit siège")]
    public void TheRestOfTheLineStays(string written) => Assert.Equal(written, Addresses.Without(written));
}
