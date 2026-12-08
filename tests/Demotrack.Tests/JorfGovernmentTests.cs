using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfGovernmentTests
{
    private const string ArticleId = "JORFARTI000000000001";
    private const string Path = "jorf/global/" + ArticleId + ".xml";
    private const string Heading = "Sont nommés membres du Gouvernement et participent au conseil des ministres pour les affaires relevant de leurs attributions :";
    private const string Appointment = "M. Camille ROBIN, haut-commissaire aux retraites.";
    private const string Delegation = "Il est délégué auprès de la ministre des solidarités et de la santé ;";
    private const string Minister = "Mme Jeanne DURAND, secrétaire d'Etat auprès du ministre de l'intérieur.";

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void ReadsTheHighCommissionerAndContinuesTheList(bool separateSegments, int ministerSegment)
    {
        var excerpts = separateSegments ? new[] { Heading, Appointment, Delegation, Minister }
            : [Heading, $"{Appointment} {Delegation}", Minister];

        var facts = JorfConnector.ReadGovernmentFacts(ArticleId, Path, excerpts);

        Assert.Collection(facts, commissioner =>
        {
            Assert.Equal("Camille ROBIN", commissioner.PersonName);
            Assert.Equal("haut-commissaire aux retraites auprès de la ministre des solidarités et de la santé",
                commissioner.GovernmentRole);
            Assert.Equal($"{Appointment} {Delegation}", commissioner.Excerpt);
            Assert.Equal(Heading, commissioner.ContextExcerpt);
            var delegationLocator = separateSegments
                ? $"{Path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segments 2–3 ({ArticleId})"
                : Locator(2);
            Assert.Equal(delegationLocator, commissioner.Locator);
            Assert.Equal(Locator(1), commissioner.ContextLocator);
            Assert.Null(commissioner.EffectiveAt);
        }, minister =>
        {
            Assert.Equal("Jeanne DURAND", minister.PersonName);
            Assert.Equal(Locator(ministerSegment), minister.Locator);
        });
    }

    [Fact]
    public void RechecksTheStoredProofAndItsEffectiveDate()
    {
        const string title = "Décret du 3 septembre 2019 relatif à la composition du Gouvernement";
        var signedOn = new DateOnly(2019, 9, 3);
        var excerpt = $"{Appointment.TrimEnd('.')}, à compter du 5 septembre 2019. {Delegation}";
        var extracted = Assert.Single(JorfConnector.ReadGovernmentFacts(ArticleId, Path, [Heading, excerpt]));

        var proof = JorfConnector.ReadGovernmentAppointmentProof(title, ArticleId, extracted.Excerpt,
            extracted.ContextExcerpt, signedOn);

        Assert.NotNull(proof);
        Assert.Equal(extracted.Id, proof.Id);
        Assert.Equal("2019-09-05", proof.EffectiveAt);
    }

    [Theory]
    [InlineData("M. Louis MARTIN est délégué auprès de la ministre des solidarités et de la santé ;")]
    [InlineData("Elle est déléguée auprès de la ministre des solidarités et de la santé ;")]
    public void StopsAtAnAppointmentWithADelegationToAnotherPerson(string delegation)
    {
        const string previous = "Mme Alice PERRIN, ministre de la culture ;";

        var facts = JorfConnector.ReadGovernmentFacts(ArticleId, Path, [Heading, previous, Appointment, delegation, Minister]);

        Assert.Equal("Alice PERRIN", Assert.Single(facts).PersonName);
    }

    private static string Locator(int segment) => $"{Path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment {segment} ({ArticleId})";
}
