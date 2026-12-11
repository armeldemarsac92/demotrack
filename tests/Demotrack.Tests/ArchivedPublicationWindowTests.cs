using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class ArchivedPublicationWindowTests
{
    [Theory]
    [InlineData(FranceInvestStudiesConnector.Source, "2024-08-31..2024-09-30", "2024-08-28..2024-08-30", 8, 27, 31)]
    [InlineData(AssembleeHearingConnector.Source, "publication:2024-09-24..2024-09-30",
        "publication:2024-09-21..2024-09-23", 9, 20, 7)]
    public void WindowsContinueBackToTheDayAfterTheFirstOpinion(string source, string firstSelector,
        string lastSelector, int opinionMonth, int opinionDay, int days)
    {
        var archiveEnd = new DateOnly(2024, 9, 30);
        var firstOpinion = new DateOnly(2024, opinionMonth, opinionDay);

        var first = Assert.IsType<ArchivedPublicationWindow>(ArchivedPublicationWindow.Create(source, archiveEnd, firstOpinion));
        Assert.Equal(firstSelector, first.Selector);
        Assert.True(CanonicalImports.IsSupported(source, first.Selector));
        Assert.Equal(days, first.Days);
        Assert.Equal(archiveEnd.AddDays(-days), first.NextArchiveEnd);

        var last = Assert.IsType<ArchivedPublicationWindow>(
            ArchivedPublicationWindow.Create(source, first.NextArchiveEnd, firstOpinion));
        Assert.Equal(lastSelector, last.Selector);
        Assert.True(CanonicalImports.IsSupported(source, last.Selector));
        Assert.Equal(3, last.Days);
        Assert.Equal(firstOpinion, last.NextArchiveEnd);
        Assert.Null(ArchivedPublicationWindow.Create(source, last.NextArchiveEnd, firstOpinion));
    }

    [Fact]
    public void NoWindowWithoutAnEligibleOpinionAndSource()
    {
        var archiveEnd = new DateOnly(2024, 3, 2);
        Assert.Null(ArchivedPublicationWindow.Create(FranceInvestStudiesConnector.Source, archiveEnd, null));
        Assert.Null(ArchivedPublicationWindow.Create(FranceInvestStudiesConnector.Source, archiveEnd, archiveEnd.AddDays(1)));
        Assert.Null(ArchivedPublicationWindow.Create("unsupported", archiveEnd, archiveEnd.AddDays(-1)));
    }

    [Fact]
    public void TheFirstRepresentableDateCanBeTheOpinionCutoff()
    {
        var cutoff = DateOnly.MinValue;
        var window = Assert.IsType<ArchivedPublicationWindow>(
            ArchivedPublicationWindow.Create(FranceInvestStudiesConnector.Source, cutoff.AddDays(1), cutoff));

        Assert.Equal("0001-01-02..0001-01-02", window.Selector);
        Assert.Equal(cutoff, window.NextArchiveEnd);
        Assert.Null(ArchivedPublicationWindow.Create(FranceInvestStudiesConnector.Source, cutoff, cutoff));
    }

    [Theory]
    [InlineData(17, null, null)]
    [InlineData(18, "publication:2024-07-18..2024-07-18", 1)]
    [InlineData(23, "publication:2024-07-18..2024-07-23", 6)]
    public void AssemblyWindowsBeginWithTheSeventeenthLegislature(int day, string? selector, int? days)
    {
        const string source = AssembleeHearingConnector.Source;
        var date = new DateOnly(2024, 7, day);
        var earlier = new DateOnly(2024, 7, 1);

        var archived = ArchivedPublicationWindow.Create(source, date, earlier);
        var recent = ArchivedPublicationWindow.Resume(source, date, earlier);

        Assert.Equal(selector, archived?.Selector);
        Assert.Equal(days, archived?.Days);
        Assert.Equal(selector, recent?.Selector);
        Assert.Equal(days, recent?.Days);
    }

    [Theory]
    [InlineData(null, 24, 30)]
    [InlineData(28, 24, 30)]
    [InlineData(1, 2, 8)]
    [InlineData(8, 9, 15)]
    public void AssemblyRecentWindowsResumeOutagesInDateOrder(int? coveredDay, int fromDay, int throughDay)
    {
        var today = new DateOnly(2024, 9, 30);
        DateOnly? covered = coveredDay is { } day ? new DateOnly(2024, 9, day) : null;

        var recent = Assert.IsType<RecentPublicationWindow>(
            ArchivedPublicationWindow.Resume(AssembleeHearingConnector.Source, today, covered));

        Assert.Equal($"publication:2024-09-{fromDay:D2}..2024-09-{throughDay:D2}", recent.Selector);
        Assert.Equal(new DateOnly(2024, 9, throughDay), recent.Through);
        Assert.Equal(7, recent.Days);
    }

    [Fact]
    public void SingleDayRetriesAdvanceFromTheOutstandingEndOfEachWindow()
    {
        const string source = AssembleeHearingConnector.Source;
        var today = new DateOnly(2024, 9, 30);
        var covered = new DateOnly(2024, 9, 27);
        var opinion = new DateOnly(2024, 9, 1);

        var recent = Assert.IsType<RecentPublicationWindow>(ArchivedPublicationWindow.Resume(source, today, covered, limit: 1));
        var archived = Assert.IsType<ArchivedPublicationWindow>(ArchivedPublicationWindow.Create(source, today, opinion, limit: 1));

        Assert.Equal(new RecentPublicationWindow("publication:2024-09-28..2024-09-28", covered.AddDays(1), 1), recent);
        Assert.Equal(new ArchivedPublicationWindow("publication:2024-09-30..2024-09-30", today.AddDays(-1), 1), archived);
    }
}
