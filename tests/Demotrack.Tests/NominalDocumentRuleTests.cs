using Demotrack.Canonical.Knowledge;
using Xunit;

namespace Demotrack.Tests;

public sealed class NominalDocumentRuleTests
{
    [Theory]
    [InlineData("https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000000001#JORFARTI000000000002", "JORFTEXT000000000001#JORFARTI000000000002")]
    [InlineData("https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000000001", "JORFTEXT000000000001")]
    [InlineData("https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000000000002", "JORFARTI000000000002")]
    [InlineData("https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000000000002#JORFARTI000000000003", null)]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?cidTexte=JORFTEXT000000000001", "JORFTEXT000000000001")]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?dateTexte=&cidTexte=JORFTEXT000000000001#JORFARTI000000000002", "JORFTEXT000000000001#JORFARTI000000000002")]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?cidTexte=JORFTEXT000000000001&cidTexte=JORFTEXT000000000002", null)]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?cidTexte=JORFTEXT000000000001&cid%54exte=JORFTEXT000000000002", null)]
    [InlineData("https://www.legifrance.gouv.fr.example.org/affichTexte.do?cidTexte=JORFTEXT000000000001", null)]
    [InlineData("https://www.legifrance.gouv.fr.example.org/jorf/id/JORFTEXT000000000001", null)]
    [InlineData("https://www.legifrance.gouv.fr/jorf/jo?cidTexte=JORFTEXT000000000001", null)]
    public void NormalizesOnlyOfficialDocumentReferences(string url, string? expected)
    {
        Assert.Equal(expected, NominalDocumentRule.ReferenceId(url));
    }

    [Theory]
    [InlineData("Mme Camille Robin est nommée directrice générale des études, sous réserve de son acceptation, à compter du 8 janvier 2025.")]
    [InlineData("Mme Camille Robin, sous réserve de son acceptation, est nommée directrice générale des études, à compter du 8 janvier 2025.")]
    [InlineData("Mme Camille Robin est nommée directrice générale des études, à compter du 8 janvier 2025, pour une durée de six mois.")]
    [InlineData("Mme Camille Robin est nommée directrice générale des études, avec une mission complémentaire à compter du 8 janvier 2025.")]
    [InlineData("Mme Camille Robin est nommée directrice générale des études à l'administration centrale du ministère de l'intérieur où elle assure une mission complémentaire, à compter du 8 janvier 2025.")]
    public void NominationMustEstablishAnUnconditionalAssignmentAtTheObservationDate(string excerpt)
    {
        Assert.False(NominalDocumentRule.Corroborates(Nomination() with
        {
            Excerpt = excerpt,
            ObservedOn = new DateOnly(2025, 9, 1)
        }));
    }

    [Fact]
    public void AppointmentCanSpecifyItsAdministrativeLocationBeforeItsEffectiveDate()
    {
        var nomination = Nomination() with
        {
            ReferenceId = "JORFTEXT000052858839",
            ClaimantName = "Laurent Touvet",
            SubjectName = "Laurent TOUVET",
            ClaimedRole = "Directeur général",
            ClaimedOrganization = "Direction générale des étrangers en France",
            ObservedOn = new DateOnly(2025, 12, 9),
            Excerpt = "M. Laurent TOUVET est nommé directeur général des étrangers en France à l'administration centrale du ministère de l'intérieur, à compter du 8 décembre 2025.",
            PublishedOn = new DateOnly(2025, 11, 27),
            EffectiveOn = new DateOnly(2025, 12, 8)
        };

        Assert.True(NominalDocumentRule.Corroborates(nomination));
    }

    [Fact]
    public void RequiresDocumentedAssignmentAndEffectiveDate()
    {
        var nomination = Nomination();

        Assert.True(NominalDocumentRule.Corroborates(nomination));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { ReferenceId = "" }));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { ClaimedOrganization = "Direction générale des archives" }));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { EffectiveOn = null }));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { ObservedOn = new DateOnly(2025, 1, 5) }));
    }

    [Fact]
    public void HistoricalAssignmentRequiresTheCitedAppointmentToMatchItsStart()
    {
        var nomination = Nomination() with
        {
            ClaimedStart = new DateOnly(2025, 1, 8),
            ClaimedEnd = new DateOnly(2025, 1, 15)
        };
        Assert.True(NominalDocumentRule.Corroborates(nomination));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { ClaimedStart = new DateOnly(2025, 1, 9) }));

        var cessation = nomination with
        {
            DecisionKind = "fin_fonctions",
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de directrice générale des études, à compter du 15 janvier 2025.",
            EffectiveOn = new DateOnly(2025, 1, 15)
        };
        Assert.False(NominalDocumentRule.Contradicts(cessation, nomination.ClaimedStart!.Value));
        Assert.True(NominalDocumentRule.Contradicts(cessation with { ClaimedEnd = new DateOnly(2025, 1, 16) },
            nomination.ClaimedStart.Value));
    }

    [Fact]
    public void CitedCabinetPositionCanContainItsOrganization()
    {
        var nomination = Nomination() with
        {
            ClaimedRole = "Conseillère technique au cabinet du ministre de l’Intérieur",
            ClaimedOrganization = "Cabinet du ministre de l’Intérieur",
            ClaimedStart = new DateOnly(2025, 1, 8),
            ClaimedEnd = new DateOnly(2025, 1, 15),
            Excerpt = "Mme Camille Robin est nommée conseillère technique au cabinet du ministre de l’Intérieur à compter du 8 janvier 2025."
        };
        Assert.True(NominalDocumentRule.Corroborates(nomination));
        Assert.False(NominalDocumentRule.Corroborates(nomination with { ClaimedOrganization = "Cabinet du ministre des Armées" }));
    }

    [Fact]
    public void CessationMustApplyAtTheDateOfTheDirectoryObservation()
    {
        var nomination = Nomination();
        var cessation = nomination with
        {
            DecisionKind = "fin_fonctions",
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de directrice générale des études, à compter du 15 janvier 2025.",
            EffectiveOn = new DateOnly(2025, 1, 15),
            PublishedOn = new DateOnly(2025, 1, 14),
            ReferenceId = ""
        };
        var appointedOn = nomination.EffectiveOn!.Value;

        Assert.True(NominalDocumentRule.Contradicts(cessation, appointedOn));
        Assert.True(NominalDocumentRule.Contradicts(cessation with { SubjectName = " Camille Robin" }, appointedOn));
        Assert.False(NominalDocumentRule.Contradicts(
            cessation with { PublishedOn = new DateOnly(2025, 2, 1) }, appointedOn));
        var undated = cessation with
        {
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de directrice générale des études.",
            EffectiveOn = null
        };
        Assert.False(NominalDocumentRule.Contradicts(undated, appointedOn));
        Assert.True(NominalDocumentRule.Contradicts(
            undated with { ReferenceId = "JORFARTI000000000003" }, appointedOn));
    }

    private static NominalDocumentCandidate Nomination() => new(
        Guid.Empty, Guid.Empty, 1, 2, "JORFTEXT000000000001", "Camille ROBIN", "Camille Robin",
        "Directrice générale", "Direction générale des études", new DateOnly(2025, 1, 20), "nomination",
        "Mme Camille Robin est nommée directrice générale des études, à compter du 8 janvier 2025.",
        new DateOnly(2025, 1, 2), new DateOnly(2025, 1, 8));
}
