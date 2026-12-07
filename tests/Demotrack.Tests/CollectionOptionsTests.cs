using Demotrack.Canonical;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Demotrack.Tests;

public sealed class CollectionOptionsTests
{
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
}
