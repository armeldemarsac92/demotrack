using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpSingleMemberCompanyProjectTests
{
    private const string Number = "2034-A-901";
    private const string Company = "Atelier des Brumes SARL";
    private const string Parent = "Ember Circuit Holdings";
    private const string FrenchTitle = "directeur des affaires publiques";
    private const string Locator = "Page 2, paragraphe 2, phrase 1";
    private static readonly DateOnly OpinionOn = new(2034, 5, 4);

    [Theory]
    [InlineData("Monsieur Mérelune", " (« Director of Public Affairs »)")]
    [InlineData("Monsieur Loïc Mérelune", "")]
    public void ReadsOnlyTheNamedSubsidiaryAndFrenchTitleAsThePlannedMove(string applicant, string translation)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(Project(applicant, Company, Parent, FrenchTitle, translation)));
        Assert.Null(subject.Employment);
        Assert.Null(subject.Branch);

        const string reference = "https://example.test/avis.pdf";
        var collectedAt = new DateTimeOffset(2034, 5, 4, 0, 0, 0, TimeSpan.Zero);
        var catalogue = new ObservationDocument("catalogue", "1", "HATVP", "Catalogue", "https://example.test/catalogue",
            "Conditions HATVP", collectedAt, null, "catalogue-sha256");
        var opinion = new EthicsOpinionObservation(new ObservationEvidence("synthetic-opinion", "Tableau", "official_record",
            OpinionOn, [reference], Document: catalogue), Number, OpinionOn, "Reconversion professionnelle (agent)", null, reference);
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, new("pdf-sha256", collectedAt, subject));

        var project = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        var employer = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(),
            organization => organization.SourceEntityId == project.OrganizationKey);
        Assert.Equal(FrenchTitle, project.Title);
        Assert.Equal((Company, "entreprise unipersonnelle à responsabilité limitée"), (employer.DisplayName, employer.OriginalType));
        Assert.Equal(Locator, project.Evidence.Locator);
        Assert.False(project.Evidence.IsPublic);
        Assert.False(employer.Evidence.IsPublic);
        Assert.Null(project.EffectiveFrom);
        Assert.Null(project.EffectiveTo);
        Assert.DoesNotContain(snapshot.Observations.OfType<OrganizationObservation>(), organization => organization.DisplayName == Parent);
    }

    [Theory]
    [InlineData("Atelier des Brumes SARL ou Verrerie des Cimes EURL", Parent, FrenchTitle, "")]
    [InlineData(Company, "Atelier des Brumes EURL", FrenchTitle, "")]
    [InlineData(Company, Parent, "directeur des affaires publiques à compter de mai 2035", "")]
    [InlineData(Company, Parent, FrenchTitle, " (« Director of Public Affairs or Operations Manager »)")]
    [InlineData(Company, Parent, FrenchTitle, " (« Director of Public Affairs pending approval »)")]
    public void KeepsTheOfficeWithoutRecordingAnAmbiguousOrQualifiedProject(string company, string parent, string title, string translation)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(Project("Monsieur Mérelune", company, parent, title, translation)));

        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void RequiresThePageTwoProjectToNameTheApplicant()
    {
        Assert.Null(Extract(Project("Monsieur Côme Mérelune", Company, Parent, FrenchTitle, "")));
    }

    private static string Project(string applicant, string company, string parent, string title, string translation) =>
        $"{applicant} souhaite rejoindre l’entreprise unipersonnelle à responsabilité limitée (EURL) {company}, " +
        $"filiale française de la société {parent}, en qualité de {title}{translation}.";

    private static HatvpMobilitySubject? Extract(string project) => HatvpMobilityOpinionConnector.Extract($"""
        1
        Avis n° {Number} du 4 mai 2034 relatif à la mobilité professionnelle de Monsieur Loïc Mérelune
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Monsieur Loïc Mérelune, qui a exercé les fonctions de conseiller technique au sein de son cabinet du 8 juin 2030 au 7 mars 2032.
        """, Number, OpinionOn, page => page == 2 ? $"2\n2. {project}\nI. La saisine" : throw new InvalidOperationException());
}
