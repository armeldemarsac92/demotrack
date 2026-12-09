using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpContinuedCabinetAssignmentTests
{
    private const string Number = "2026-203";
    private static readonly DateOnly OpinionOn = new(2026, 9, 22);
    private const string PreviousMuseumsOffice = "il a exercé les mêmes fonctions au sein du cabinet de la ministre déléguée " +
        "auprès du Premier ministre, chargée des musées";
    private const string EditorialOffice = "a occupé le poste de rédacteur au sein du cabinet de la ministre de la cohésion";

    [Theory]
    [InlineData("il", "rédacteur")]
    [InlineData("Monsieur Antoine Lesage", "rédacteur au sein du cabinet de la ministre de la cohésion")]
    public void ReadsTheDatedCabinetContinuationsBeforeAnExplicitEmployerProject(string editorialSubject, string editorialTitle)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(PreviousMuseumsOffice, editorialSubject + " " + EditorialOffice));
        Assert.Equal(4, subject.Offices.Length);
        Assert.Equal((editorialTitle, "cabinet de la ministre de la cohésion", new DateOnly(2024, 10, 9), new DateOnly(2025, 1, 11)),
            (subject.Offices[2].Title, subject.Offices[2].Organization, subject.Offices[2].StartsOn!.Value, subject.Offices[2].EndsOn!.Value));
        Assert.Equal(("rédacteur", new DateOnly(2025, 1, 18), new DateOnly(2025, 3, 29)),
            (subject.Offices[3].Title, subject.Offices[3].StartsOn!.Value, subject.Offices[3].EndsOn!.Value));
        Assert.Equal("Page 1, paragraphe 1, phrase 4 ; Page 1, paragraphe 1, phrase 3", subject.Offices[3].Locator);

        var move = Assert.IsType<HatvpPlannedMove>(subject.PlannedMove);
        Assert.Equal(("Studios du Nord +", "chargé de mission affaires publiques", "société anonyme"),
            (move.Organization, move.Title, move.OrganizationType));
        Assert.Equal("Page 1, paragraphe 1, phrase 5", move.Locator);
        Assert.Null(subject.Employment);
    }

    [Theory]
    [InlineData("Madame Louise Marin a exercé les mêmes fonctions dans cet organisme")]
    [InlineData(PreviousMuseumsOffice + " ou de la ministre de l’éducation nationale")]
    public void DoesNotFollowAnUncertainSubjectOrAnotherCabinetIntoTheProject(string earlierSentence)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(earlierSentence));
        Assert.Equal(3, subject.Offices.Length);
        Assert.Null(subject.PlannedMove);
    }

    [Fact]
    public void DoesNotRecordAnEditorialRoleWhenItsCabinetIsAmbiguous()
    {
        var historicalRole = "Monsieur Antoine Lesage " + EditorialOffice + " ou de la ministre de la justice";
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(PreviousMuseumsOffice, historicalRole));
        Assert.Equal(2, subject.Offices.Length);
        Assert.Null(subject.PlannedMove);
    }

    private static HatvpMobilitySubject? Extract(string priorCabinetOffice, string editorialOffice = "il " + EditorialOffice) =>
        HatvpMobilityOpinionConnector.Extract($"""
        Avis n° {Number} du 22 septembre 2026 relatif à la mobilité professionnelle de Monsieur Antoine Lesage
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. Le Premier ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
        Monsieur Antoine Lesage, qui a exercé, du 2 avril au 5 septembre 2025, les fonctions de conseiller parlementaire
        au sein du cabinet de la ministre des transports.
        Précédemment, du 28 juin 2024 au 8 octobre 2024, l’intéressé a exercé les fonctions de collaborateur parlementaire à l’Assemblée nationale.
        Du 9 octobre 2024 au 11 janvier 2025, {editorialOffice}.
        Du 18 janvier au 29 mars 2025, {priorCabinetOffice}.
        Monsieur Lesage souhaite rejoindre la société anonyme Studios du Nord +, intervenant dans le secteur culturel,
        en qualité de chargé de mission affaires publiques.
        I. La saisine
        """, Number, OpinionOn);
}
