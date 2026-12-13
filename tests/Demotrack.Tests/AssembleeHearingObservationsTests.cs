using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingObservationsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovingTheAffiliationKeepsItsWithdrawalKey(bool duplicateFirst)
    {
        var fixture = Report();
        var before = Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture).Observations.OfType<PositionObservation>());
        var moved = fixture.Affiliations[0] with { Locator = "Annexe 1, paragraphe 6" };
        var duplicate = moved with { Locator = "Annexe 1, paragraphe 9" };
        var result = fixture with
        {
            Affiliations = duplicateFirst ? [duplicate, moved] : [moved, duplicate]
        };
        var after = Assert.Single(AssembleeHearingObservations.BuildSnapshot(result).Observations.OfType<PositionObservation>());

        Assert.Equal(before.Evidence.ExternalId, Assert.Single(AssembleeHearingObservations.DuplicatePositionKeys(result)));
        Assert.Equal(before.Evidence.ExternalId, after.Evidence.ExternalId);
        Assert.Equal(result.Affiliations[0].Locator, after.Evidence.Locator);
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

    [Theory]
    [InlineData("paragraphe")]
    [InlineData("liste")]
    public void ReviewedCorrectionPreservesOnlyTheSelectedPositionKey(string block)
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / {block} 4";
        var previous = fixture.Affiliations[0] with { Locator = locator };
        var sibling = previous with { Role = "membre du conseil" };
        var corrected = previous with
        {
            Organization = "Agence fictive",
            Role = "directeur des affaires publiques",
            Locator = $"{locator} / organisme au paragraphe 3 / note début"
        };
        var result = fixture with { Affiliations = [corrected, sibling] };
        var previousKey = PositionKey(fixture, previous);
        var correctedKey = PositionKey(fixture, corrected);
        var keys = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [new(previousKey, correctedKey, locator)]));

        var snapshot = AssembleeHearingObservations.BuildSnapshot(result, "analysis", keys);
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), row => row.Evidence.ExternalId == previousKey);
        Assert.Equal(corrected.Role, position.Title);
        Assert.Equal(corrected.Organization, position.AffiliationOrganizationLabel);
        Assert.Equal(corrected.Locator, position.Evidence.Locator);
        Assert.Contains(new ObservationWithdrawalKey("observation", correctedKey, CarryForward: true), position.Evidence.WithdrawalKeys!);
        Assert.Contains(snapshot.Observations.OfType<PositionObservation>(), row => row.Evidence.ExternalId == PositionKey(fixture, sibling));
        Assert.All(snapshot.Observations.Where(row => row != position), row =>
            Assert.DoesNotContain(row.Evidence.WithdrawalKeys!, key => key.Scope == "observation"));
    }

    [Fact]
    public void CorrectionRequiresTheSamePersonAndAnUnambiguousPrimaryLine()
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / paragraphe 4";
        var previous = fixture.Affiliations[0] with { Locator = locator };
        var corrected = previous with { Role = "directeur des affaires publiques" };
        var correction = new AssembleeHearingCorrection(PositionKey(fixture, previous), PositionKey(fixture, corrected), locator);
        var result = fixture with { Affiliations = [corrected] };

        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction with { Locator = locator + "0" }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result,
            [correction with { PreviousKey = PositionKey(fixture, previous with { RawName = "Lise Bazin" }) }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result with { Affiliations = [previous, corrected] }, [correction]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result with
        {
            Affiliations = [corrected, corrected with { Locator = locator + "0" }]
        }, [correction]));
    }

    [Fact]
    public void CorrectionsCannotShareAKey()
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / paragraphe 4";
        var previous = fixture.Affiliations[0];
        var corrected = previous with { Role = "directeur des affaires publiques", Locator = locator };
        var sibling = corrected with { Role = "membre du conseil" };
        var correction = new AssembleeHearingCorrection(PositionKey(fixture, previous), PositionKey(fixture, corrected), locator);
        var result = fixture with { Affiliations = [corrected, sibling] };

        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction, correction with { CorrectedKey = PositionKey(fixture, sibling) }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction, correction with
        {
            PreviousKey = PositionKey(fixture, previous with { Role = "administrateur" })
        }]));
    }

    [Fact]
    public void ReviewedRetirementRequiresAnOmittedPositionAndADistinctKey()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var retirement = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator);
        var empty = fixture with { Affiliations = [] };
        var retained = previous with { Role = "membre du conseil" };
        var result = fixture with { Affiliations = [retained] };

        Assert.True(AssembleeHearingObservations.MatchRetirements(empty, [retirement], null));
        Assert.True(AssembleeHearingObservations.MatchRetirements(result, [retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture, [retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [retirement, retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result,
            [retirement with { PreviousKey = "another-report" + retirement.PreviousKey }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result,
            [retirement with { Locator = retirement.Locator + " / note 1" }], null));

        var correction = new AssembleeHearingCorrection(retirement.PreviousKey, PositionKey(fixture, retained), retained.Locator);
        var mapping = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [correction]));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [retirement], mapping));
    }

    [Fact]
    public void ReviewedSplitKeepsTwoNaturalKeysAndSharesOnlyTheFormerWithdrawalKey()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var first = previous with { Role = "juriste", Locator = previous.Locator + " / organisme au paragraphe 3" };
        var second = previous with { Role = "membre du conseil", Organization = "Agence fictive" };
        var result = fixture with { Affiliations = [first, second] };
        var successors = new[] { PositionKey(fixture, first), PositionKey(fixture, second) };
        var split = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator, successors);

        Assert.True(AssembleeHearingObservations.MatchRetirements(result, [split], null));
        var snapshot = AssembleeHearingObservations.BuildSnapshot(result, "analysis", retirements: [split]);
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(successors, positions.Select(position => position.Evidence.ExternalId));
        Assert.All(positions, position => Assert.Equal(
            new ObservationWithdrawalKey("observation", split.PreviousKey, CarryForward: false),
            Assert.Single(position.Evidence.WithdrawalKeys!, key => key.Scope == "observation")));
        Assert.All(snapshot.Observations.Where(observation => observation is not PositionObservation), row =>
            Assert.DoesNotContain(row.Evidence.WithdrawalKeys!, key => key.Scope == "observation"));
    }

    [Fact]
    public void ReviewedSplitRejectsAmbiguousSuccessorsAndConflictingDecisions()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var first = previous with { Role = "juriste" };
        var second = previous with { Role = "membre du conseil" };
        var firstKey = PositionKey(fixture, first);
        var secondKey = PositionKey(fixture, second);
        var result = fixture with { Affiliations = [first, second] };
        var split = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator, [firstKey, secondKey]);

        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Locator = previous.Locator + "0" }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Successors = [firstKey, firstKey] }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Successors = [firstKey] }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first, first, second] }, [split], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first] }, [split], null));
        var anotherPerson = second with { RawName = "Lise Bazin" };
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first, anotherPerson] },
            [split with { Successors = [firstKey, PositionKey(fixture, anotherPerson)] }], null));

        var anotherPreviousKey = PositionKey(fixture, previous with { Role = "administrateur" });
        var correction = new AssembleeHearingCorrection(anotherPreviousKey, firstKey, previous.Locator);
        var corrections = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [correction]));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split], corrections));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split, split with { PreviousKey = anotherPreviousKey }], null));
    }

    private static string PositionKey(AssembleeHearingReportRead fixture, AssembleeHearingAffiliation affiliation) =>
        Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture with { Affiliations = [affiliation] })
            .Observations.OfType<PositionObservation>()).Evidence.ExternalId;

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
