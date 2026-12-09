using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EcologieBiographyConnectorTests
{
    [Theory]
    [InlineData("Directrice chez l’entreprise Atelier des Dunes", "Directrice", "Atelier des Dunes", "unknown")]
    [InlineData("Collaboratrice du Fonds des estuaires", "Collaboratrice", "Fonds des estuaires", "unknown")]
    [InlineData("Vice-présidente du conseil départemental de Hautes-Rives", "Vice-présidente", "conseil départemental de Hautes-Rives", "public")]
    [InlineData("Maire de L’Isle-Verte", "Maire", "L’Isle-Verte", "public")]
    [InlineData("Chargée de mission au cabinet du ministre des Transports fluviaux", "Chargée de mission", "cabinet du ministre des Transports fluviaux", "public")]
    [InlineData("Chef du cabinet du ministre des Transports fluviaux", "Chef du cabinet", "cabinet du ministre des Transports fluviaux", "public")]
    [InlineData("Directrice des activités d’Outre-mer à l’AMD", "Directrice des activités d’Outre-mer", "AMD", "unknown")]
    [InlineData("Elle anime des émissions sur Radio des îles", "Anime des émissions", "Radio des îles", "unknown")]
    public void Reads_the_role_and_organization_printed_in_the_notice(string clause, string title, string name, string sector)
    {
        var position = Assert.Single(EcologieBiographyConnector.ReadPositions(
            clause + " (2012-2016)", "Camille Tisserand", "Parcours professionnel, élément 1"));

        Assert.Equal(title, position.Title);
        Assert.Equal(name, position.OrganizationName);
        Assert.Equal(sector, position.Sector);
        Assert.Equal("2012", position.StartsAt);
        Assert.Equal("2016", position.EndsAt);
    }

    [Theory]
    [InlineData("Directrice chez l’entreprise Atelier des Dunes et chez Horizon Maritime")]
    [InlineData("Présidente de la Fondation des îles ou de l’Association des estuaires")]
    [InlineData("Chargée de mission pour une association")]
    [InlineData("Directrice du Numérique")]
    [InlineData("Membre de la direction générale de l’ARD, chargée du Pacifique et de l’Océan Indien")]
    [InlineData("Responsable de projet aux ministères de l’Industrie et des Finances")]
    [InlineData("Directrice de projet à La Rochelle")]
    [InlineData("Directrice chez Horizon et secrétaire chez Rivages")]
    [InlineData("Louis Durand est directeur chez Horizon (2010-2012) et secrétaire chez Rivages")]
    [InlineData("Louis de Saint-Rive est directeur chez Horizon (2010-2012) et secrétaire chez Rivages")]
    public void Ignores_ambiguous_or_unnamed_affiliations(string clause)
    {
        Assert.Empty(EcologieBiographyConnector.ReadPositions(
            clause + " (2012-2016)", "Camille Tisserand", "Parcours professionnel, élément 1"));
    }

    [Fact]
    public void Identifies_the_same_documentary_cabinet_in_two_title_forms()
    {
        var advisor = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Conseillère au cabinet du ministre des Transports fluviaux (2012-2016)", "Camille Tisserand", "Élément 1"));
        var chief = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Cheffe de cabinet du ministre des Transports fluviaux (2016-2018)", "Camille Tisserand", "Élément 2"));

        Assert.Equal(advisor.OrganizationId, chief.OrganizationId);
        Assert.Equal("Cabinet ministériel", chief.OrganizationType);
    }
}
