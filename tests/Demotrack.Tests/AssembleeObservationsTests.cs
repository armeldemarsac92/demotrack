using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeObservationsTests
{
    [Theory]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PA1234567", "PA1234567", true)]
    [InlineData(AssembleeConnector.ArchiveSource, AssembleeConnector.ArchiveUrl, "PA1234567", "PA1234567", false)]
    [InlineData(AssembleeConnector.ArchiveSource, AssembleeConnector.ExportUrl, "PA1234567", "PA1234567", null)]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PA1234567", "PA1234568", null)]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PAX", "PAX", null)]
    public void RegistrationRequiresTheIdentifiedRecordFromTheOfficialEdition(string source, string url, string id,
        string locatorId, bool? primary)
    {
        const string time = "2026-03-03T08:00:00Z";
        var document = new SourceDocument("roster", "Assemblée nationale", "Mandats", "roster", url, "Mandats",
            time, time, "amo.json.zip", "Licence ouverte", new string('a', 64));
        var locator = $"json/acteur/{locatorId}.json#$.acteur";
        var actor = new AssembleeActor(id, "Camille", "Exemple", locator + ".etatCivil.ident", null, null,
            "https://www.hatvp.fr/pages_nominatives/exemple-camille");
        var snapshot = AssembleeObservations.Map(new AssembleeSnapshot(document, [actor], [], [], [], 1, 0, 0, time), source);
        var mapped = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(primary is null ? null : new PersonRegistration(AssembleeConnector.Source, id, primary.Value,
            new FilingReference(HatvpConnector.Source, "https://www.hatvp.fr/pages_nominatives/exemple-camille",
                locator + ".uri_hatvp")), mapped.OfficialId);
    }
}
