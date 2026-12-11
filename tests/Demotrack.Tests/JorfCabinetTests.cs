using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfCabinetTests
{
    [Fact]
    public void ReadsThePublishedAppointmentToTheCitizenshipCabinet()
    {
        const string articleId = "JORFARTI000046114043";
        const string path = "jorf/global/" + articleId + ".xml";
        const string excerpt = "M. Bertrand BEY est nommé directeur adjoint du cabinet au cabinet de la secrétaire d'État auprès du ministre de l'intérieur et des outre-mer, chargée de la citoyenneté, à compter du 16 août 2022.";

        var fact = Assert.Single(JorfConnector.ReadInstitutionalFacts(articleId, path, [excerpt]));

        Assert.Equal("nomination", fact.Kind);
        Assert.Equal("Bertrand BEY", fact.PersonName);
        Assert.Equal("2022-08-16", fact.EffectiveAt);
        Assert.Equal(excerpt, fact.Excerpt);
        Assert.Equal(articleId, fact.ArticleId);
        Assert.Equal($"{path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 1 ({articleId})", fact.Locator);
    }

    [Theory]
    [InlineData("du secrétaire d'Etat, porte-parole du Gouvernement")]
    [InlineData("de la secrétaire d’État auprès du ministre de l'intérieur")]
    public void ReadsCollectiveAppointmentsWithTheirCabinetAndEffectiveDate(string cabinet)
    {
        const string articleId = "JORFARTI000000000001";
        const string member = "Mme Camille ROBIN, conseillère en charge de la communication.";
        var heading = $"Sont nommés au cabinet {cabinet}, à compter du 8 novembre 2021 :";

        var fact = Assert.Single(JorfConnector.ReadInstitutionalFacts(articleId, articleId + ".xml", [heading, member]));

        Assert.Equal("Camille ROBIN", fact.PersonName);
        Assert.Equal("2021-11-08", fact.EffectiveAt);
        Assert.Equal(member, fact.Excerpt);
        Assert.Equal(heading, fact.ContextExcerpt);
    }
}
