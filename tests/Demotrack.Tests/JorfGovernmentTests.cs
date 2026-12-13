using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfGovernmentTests
{
    private const string Title = "Décret du 3 septembre 2019 relatif à la composition du Gouvernement";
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

        var article = new JorfMeasureArticle("JORFTEXT000000000001", ArticleId, Path, Title,
            JorfConnector.GovernmentMeasureKind, excerpts);
        var contextEnd = separateSegments ? "3" : "null";
        var facts = JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[
              {"article":"{{ArticleId}}","kind":"nomination","name":"Camille ROBIN",
               "role":"haut-commissaire aux retraites auprès de la ministre des solidarités et de la santé",
               "effective_at":null,"segment":2,"scope_segment":1,"scope_end_segment":{{contextEnd}}},
              {"article":"{{ArticleId}}","kind":"nomination","name":"Jeanne DURAND",
               "role":"secrétaire d'Etat auprès du ministre de l'intérieur",
               "effective_at":null,"segment":{{ministerSegment}},"scope_segment":1,"scope_end_segment":null}]}
            """);

        Assert.Collection(facts, commissioner =>
        {
            Assert.Equal("Camille ROBIN", commissioner.PersonName);
            Assert.Equal("haut-commissaire aux retraites auprès de la ministre des solidarités et de la santé",
                commissioner.ExtractedRoleTitle);
            Assert.Equal($"{Appointment} {Delegation}", commissioner.Excerpt);
            Assert.Equal(Heading, commissioner.ContextExcerpt);
            Assert.Equal(separateSegments
                ? $"{Path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segments 2–3 ({ArticleId})"
                : Locator(2), commissioner.Locator);
            Assert.Equal(Locator(1), commissioner.ContextLocator);
            Assert.Null(commissioner.EffectiveAt);
            Assert.Equal("jorf:fact:07812d8e95d112f0ca6b8c1480edbaff44ca189e185dcad8abed352f076543b1", commissioner.Id);
            var proof = JorfConnector.ReadGovernmentAppointmentProof(Title, ArticleId, commissioner.Excerpt,
                commissioner.ContextExcerpt, new DateOnly(2019, 9, 3));
            Assert.NotNull(proof);
            Assert.Equal(commissioner.Id, proof.Id);
            Assert.Equal(commissioner.ExtractedRoleTitle, proof.GovernmentRole);
        }, minister =>
        {
            Assert.Equal("Jeanne DURAND", minister.PersonName);
            Assert.Equal(Locator(ministerSegment), minister.Locator);
        });
    }

    [Fact]
    public void RechecksTheStoredProofAndItsEffectiveDate()
    {
        var signedOn = new DateOnly(2019, 9, 3);
        var excerpt = $"{Appointment.TrimEnd('.')}, à compter du 5 septembre 2019. {Delegation}";
        var article = new JorfMeasureArticle("JORFTEXT000000000001", ArticleId, Path, Title,
            JorfConnector.GovernmentMeasureKind, [Heading, excerpt]);
        var extracted = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{ArticleId}}","kind":"nomination","name":"Camille ROBIN",
              "role":"haut-commissaire aux retraites auprès de la ministre des solidarités et de la santé",
              "effective_at":"2019-09-05","segment":2,"scope_segment":1,"scope_end_segment":null}]}
            """));

        var proof = JorfConnector.ReadGovernmentAppointmentProof(Title, ArticleId, extracted.Excerpt,
            extracted.ContextExcerpt, signedOn);

        Assert.NotNull(proof);
        Assert.Equal(extracted.Id, proof.Id);
        Assert.Equal("2019-09-05", proof.EffectiveAt);
        Assert.Equal(extracted.ExtractedRoleTitle, proof.GovernmentRole);
    }

    [Theory]
    [InlineData("M. Louis MARTIN est délégué auprès de la ministre des solidarités et de la santé ;")]
    [InlineData("Elle est déléguée auprès de la ministre des solidarités et de la santé ;")]
    public void RejectsAnAppointmentWithADelegationToAnotherPerson(string delegation)
    {
        const string previous = "Mme Alice PERRIN, ministre de la culture ;";

        var signedOn = new DateOnly(2019, 9, 3);

        Assert.Equal("Alice PERRIN",
            JorfConnector.ReadGovernmentAppointmentProof(Title, ArticleId, previous, Heading, signedOn)?.PersonName);
        Assert.Null(JorfConnector.ReadGovernmentAppointmentProof(Title, ArticleId, $"{Appointment} {delegation}", Heading, signedOn));

        var article = new JorfMeasureArticle("JORFTEXT000000000001", ArticleId, Path, Title,
            JorfConnector.GovernmentMeasureKind, [Heading, Appointment, delegation]);
        var fact = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{ArticleId}}","kind":"nomination","name":"Camille ROBIN","role":"haut-commissaire aux retraites",
              "effective_at":null,"segment":2,"scope_segment":1,"scope_end_segment":3}]}
            """));
        Assert.Equal(Appointment, fact.Excerpt);
        Assert.Equal(Locator(2), fact.Locator);
        Assert.Equal($"{Heading}\n{Appointment}\n{delegation}", fact.ContextExcerpt);
    }

    private static string Locator(int segment) => $"{Path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment {segment} ({ArticleId})";
}
