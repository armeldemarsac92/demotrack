using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Demotrack.Tests;

public sealed class CollectionOptionsTests
{
    [Theory]
    [InlineData(true, true, "manual_import")]
    [InlineData(true, false, "scheduled_collection")]
    [InlineData(false, false, "manual_import")]
    public void SenateHearingIntroPreservesWhoSelectedTheDocument(bool scheduled, bool operatorSelected, string origin)
    {
        Assert.Equal(origin, SnapshotStore.ExecutionOrigin(null, scheduled, operatorSelected));
    }

    [Fact]
    public void CompanyLookupRemainsManualOrOnTheEnrichmentQueue()
    {
        const string siren = "123456782";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:Collection:Jobs:0:Source"] = EntrepriseConnector.Source,
            ["Canonical:Collection:Jobs:0:Selector"] = siren
        }).Build();

        Assert.True(CanonicalImports.IsSupported(EntrepriseConnector.Source, siren));
        Assert.Throws<InvalidOperationException>(() => CanonicalCollectionOptions.Read(configuration));
    }

    [Theory]
    [InlineData("biographies")]
    [InlineData("documented-transitions")]
    [InlineData("wikidata")]
    public async Task HistoricallySelectedSourcesCannotBeImportedOrScheduled(string source)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:Collection:Jobs:0:Source"] = source,
            ["Canonical:Collection:Jobs:1:Source"] = BercyBiographyConnector.Source
        }).Build();

        Assert.False(CanonicalImports.IsSupported(source, ""));
        Assert.Equal(BercyBiographyConnector.Source, Assert.Single(CanonicalCollectionOptions.Read(configuration).Schedules).Source);
        Assert.Equal(2, await CanonicalHost.RunAsync(["import", source]));
    }

    [Fact]
    public void DefaultSchedulesKeepBiographicalSourceFamilies()
    {
        var configuration = new ConfigurationBuilder().Build();
        var schedules = CanonicalCollectionOptions.Read(configuration).Schedules;

        Assert.DoesNotContain(schedules, job => HistoricalManualSources.Contains(job.Source));
        Assert.Contains(schedules, job => job.Source == EcologieBiographyConnector.Source);
        Assert.Contains(schedules, job => job.Source == BercyBiographyConnector.Source);
    }

    [Fact]
    public void HatvpDeclarationsRemainAnUnscopedDailyCollection()
    {
        var defaults = CanonicalCollectionOptions.Read(new ConfigurationBuilder().Build()).Schedules;
        var schedule = Assert.Single(defaults, job => job.Source == HatvpConnector.Source);

        Assert.Equal("", schedule.Selector);
        Assert.Equal(TimeSpan.FromDays(1), schedule.Interval);
        Assert.Equal(HatvpConnector.Source, schedule.Provider);
        Assert.True(CanonicalImports.IsSupported(schedule.Source, schedule.Selector));
        Assert.False(CanonicalImports.IsSupported(schedule.Source, "auto"));
    }

    [Fact]
    public void AssemblyHearingsAreScheduledByPublicationAndCanBeBackfilledManually()
    {
        var defaults = CanonicalCollectionOptions.Read(new ConfigurationBuilder().Build()).Schedules;
        var schedule = Assert.Single(defaults, job => job.Source == AssembleeHearingConnector.Source && job.Selector == "auto");

        Assert.Equal("auto", schedule.Selector);
        Assert.Equal(TimeSpan.FromDays(1), schedule.Interval);
        Assert.Equal(AssembleeConnector.Source, schedule.Provider);
        Assert.True(CanonicalImports.IsSupported(schedule.Source, schedule.Selector));
        Assert.True(CanonicalImports.IsSupported(schedule.Source, "2024-10-16"));
    }

    [Theory]
    [InlineData("publication:2025-01-17..2025-01-17", true)]
    [InlineData("publication:2025-01-01..2025-01-31", true)]
    [InlineData("publication:2025-01-01..2025-02-01", false)]
    [InlineData("publication:2025-01-17..2025-01-16", false)]
    [InlineData("publication:2025-01-17..2025-01-17/RAPPANR5L17B0468", false)]
    public void AssemblyPublicationBackfillsUseBoundedCatalogueWindows(string selector, bool supported)
    {
        var source = AssembleeHearingConnector.Source;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:Collection:Jobs:0:Source"] = source,
            ["Canonical:Collection:Jobs:0:Selector"] = selector
        }).Build();

        Assert.Equal(supported, CanonicalImports.IsSupported(source, selector));
        if (!supported)
        {
            Assert.Throws<InvalidOperationException>(() => CanonicalCollectionOptions.Read(configuration));
            return;
        }

        var configured = Assert.Single(CanonicalCollectionOptions.Read(configuration).Schedules);
        Assert.Equal(selector, configured.Selector);
        Assert.Equal(AssembleeConnector.Source, configured.Provider);
        Assert.Null(configured.Interval);
    }

    [Theory]
    [InlineData("/rap/l25-520/l25-5207.html")]
    [InlineData("2025-01-01..2025-01-31")]
    public void SenateHearingsUseTheDailySenateScheduleAndAllowExplicitBackfills(string selector)
    {
        var defaults = CanonicalCollectionOptions.Read(new ConfigurationBuilder().Build()).Schedules;
        var schedule = Assert.Single(defaults, job => job.Source == SenatHearingObservations.Source);
        var manualJob = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:Collection:Jobs:0:Source"] = schedule.Source,
            ["Canonical:Collection:Jobs:0:Selector"] = selector
        }).Build();

        Assert.Equal("auto", schedule.Selector);
        Assert.Equal(TimeSpan.FromDays(1), schedule.Interval);
        Assert.Equal(SenatConnector.Source, schedule.Provider);
        Assert.True(CanonicalImports.IsSupported(schedule.Source, schedule.Selector));
        Assert.True(CanonicalImports.IsSupported(schedule.Source, selector));
        var configured = Assert.Single(CanonicalCollectionOptions.Read(manualJob).Schedules);
        Assert.Equal(selector, configured.Selector);
        Assert.Equal(SenatConnector.Source, configured.Provider);
        Assert.Null(configured.Interval);
    }
}
