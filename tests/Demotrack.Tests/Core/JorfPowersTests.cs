using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfPowersTests
{
    [Theory]
    [InlineData("ministre d'Etat, garde des sceaux, ministre de la justice", "Ministère de la justice")]
    [InlineData("ministre déléguée auprès du ministre de l'intérieur, chargée de la citoyenneté", "Ministère délégué auprès du ministre de l'intérieur, chargé de la citoyenneté")]
    [InlineData("secrétaire d'État auprès du Premier ministre, chargé du numérique", "Secrétariat d'État auprès du Premier ministre, chargé du numérique")]
    [InlineData("secrétaire d'Etat auprès de la ministre des solidarités et de la santé, chargé des retraites, et participe au conseil des ministres", "Secrétariat d'Etat auprès de la ministre des solidarités et de la santé, chargé des retraites")]
    [InlineData("Première ministre, chargée de la planification écologique et énergétique", "Premier ministre")]
    [InlineData("haut-commissaire aux retraites", "Haut-commissariat aux retraites")]
    [InlineData("ministre plénipotentiaire de 2e classe", null)]
    [InlineData("haut-commissaire de la République en Nouvelle-Calédonie", null)]
    [InlineData("conseiller du ministre de l'intérieur", null)]
    public void AMinisterGivesTheNameOfTheMinistry(string office, string? ministry) => Assert.Equal(ministry, JorfPowers.Portfolio(office));

    [Fact]
    public void ADecreeNamesTheAdministrationsUnderAMinister()
    {
        // Décrets n° 2017-1066, 2017-1070 et 2024-925.
        Assert.Equal(["Secrétariat général du ministère de l'intérieur", "Inspection générale de l'administration", "Direction générale de la sécurité intérieure", "Direction générale des collectivités locales"],
            Read("du ministre d'Etat, ministre de l'intérieur", "Le ministre d'Etat, ministre de l'intérieur, a autorité sur le secrétariat général du ministère de l'intérieur, l'inspection générale de l'administration, la direction générale de la sécurité intérieure et sur les autres services mentionnés par le décret n° 2013-728 du 12 août 2013 susvisé.",
                "Il a autorité, conjointement avec le ministre de la cohésion des territoires, sur la direction générale des collectivités locales.", "Il dispose de la direction du budget."));
        Assert.Equal(["Direction générale de la cohésion sociale", "Mission interministérielle pour la protection des femmes contre les violences et la lutte contre la traite des êtres humains"],
            Read("déléguées à la secrétaire d'Etat chargée de l'égalité entre les femmes et les hommes", "Pour l'exercice de ses attributions, la secrétaire d'Etat a autorité, par délégation du Premier ministre, sur la direction générale de la cohésion sociale conjointement avec la ministre des solidarités et de la santé, ainsi que sur le délégué interministériel à la lutte contre le racisme et sur la mission interministérielle pour la protection des femmes contre les violences et la lutte contre la traite des êtres humains."));
        Assert.Equal(["Direction générale des outre-mer", "Secrétariat général du ministère de l'intérieur"],
            Read("du ministre des outre-mer", "Le ministre des outre-mer a autorité sur la direction générale des outre-mer et, conjointement avec le ministre de l'intérieur, sur le secrétariat général du ministère de l'intérieur."));
    }

    [Fact]
    public void AnAuthorityIsNotReadElsewhere()
    {
        Assert.Empty(Read("du chef d'état-major des armées", "Il a autorité sur la direction du renseignement militaire."));
        Assert.Empty(Read("du ministre de l'intérieur", "Les mots : « a autorité sur la direction générale des étrangers » sont supprimés.", "Il dispose des services placés sous l'autorité du ministre de la justice."));
    }

    private static string[] Read(string whose, params string[] lines) =>
        [.. JorfPowers.Read(new("JORFARTI1", "JORFTEXT1", $"Décret n° 2017-1 du 24 mai 2017 relatif aux attributions {whose}", null, null, "2017-05-25", lines)).OfType<Claim>().Select(c => c.Org!.Label)];
}
