using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingObservationsTests
{
    [Fact]
    public void MovingTheAffiliationKeepsItsWithdrawalKey()
    {
        var fixture = Report();
        var before = Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture).Observations.OfType<PositionObservation>());
        var moved = fixture.Affiliations[0] with { Locator = "Annexe 1, paragraphe 6" };
        var duplicate = moved with { Locator = "Annexe 1, paragraphe 9" };
        var after = Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture with
        {
            Affiliations = [moved, duplicate]
        }).Observations.OfType<PositionObservation>());

        Assert.Equal(before.Evidence.ExternalId, after.Evidence.ExternalId);
        Assert.Equal(moved.Locator, after.Evidence.Locator);
        Assert.Equal(AffiliationIdentityRole.Mention, after.AffiliationIdentityRole);
        Assert.Equal("unknown", after.TemporalStatus);
        Assert.Null(after.EffectiveFrom);
        Assert.Null(after.EffectiveTo);
        Assert.Contains(new ObservationWithdrawalKey("document", fixture.Report.HtmlUrl.AbsoluteUri), after.Evidence.WithdrawalKeys!);
    }

    [Fact]
    public void ACorrectedCatalogueDateChangesTheEditionWithoutChangingTheHtmlDigest()
    {
        var fixture = Report();
        var before = AssembleeHearingObservations.BuildSnapshot(fixture);
        var after = AssembleeHearingObservations.BuildSnapshot(fixture with
        {
            Report = fixture.Report with { PublishedAt = new DateTimeOffset(2024, 10, 29, 23, 30, 0, TimeSpan.Zero) }
        });

        Assert.Equal(before.PublicationScope, after.PublicationScope);
        Assert.Equal(before.Document.Sha256, after.Document.Sha256);
        Assert.NotEqual(before.Document.Version, after.Document.Version);
        Assert.Equal(new DateOnly(2024, 10, 30), after.Document.PublishedOn);
        Assert.Equal(after.Document.PublishedOn, Assert.Single(after.Observations.OfType<PositionObservation>()).SourcePublishedOn);
    }

    private static AssembleeHearingReportRead Report()
    {
        const string key = "AVISANR5L17B0101-tI";
        var report = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16),
            new DateTimeOffset(2024, 10, 31, 21, 20, 0, TimeSpan.FromHours(1)));
        var document = new SourceDocument("fixture:hearing", "Assemblée nationale", "Avis parlementaires", key,
            report.HtmlUrl.AbsoluteUri, report.Title, "2024-11-02T10:00:00Z", null, $"{key}.html", "Licence ouverte", new string('a', 64));
        return new AssembleeHearingReportRead(report, document,
            [new("Atelier fictif", "Gaël d’Arcy", "responsable des affaires publiques", "Annexe 1, paragraphe 4", "M. Gaël d’Arcy, responsable des affaires publiques")]);
    }
}
