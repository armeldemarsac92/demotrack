using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatObservationsTests
{
    [Theory]
    [InlineData(SenatConnector.ExportUrl, "A1234B", "export_sens.sql#L12 (sen:A1234B)", true)]
    [InlineData("https://example.test/roster.zip", "12345A", "export_sens.sql#L12 (sen:12345A)", false)]
    [InlineData(SenatConnector.ExportUrl, "12345A", "export_sens.sql#L12 (sen:12345B)", false)]
    [InlineData(SenatConnector.ExportUrl, "12345A", "export_sens.sql#sen:12345A", false)]
    [InlineData(SenatConnector.ExportUrl, "1234-A", "export_sens.sql#L12 (sen:1234-A)", false)]
    public void RegistrationRequiresTheIdentifiedRowFromTheOfficialEdition(string url, string id, string locator, bool official)
    {
        const string time = "2026-03-03T08:00:00Z";
        var document = new SourceDocument("roster", "Sénat", "Mandats", "roster", url, "Mandats",
            time, time, SenatConnector.SenatorsFile, SenatConnector.License, new string('a', 64));
        var actor = new SenatActor(id, "Camille", "Exemple", locator, null, null);
        var snapshot = SenatObservations.Map(new SenatSnapshot(document, [actor], [], [], [], 1, 0, 0));
        var mapped = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(official ? new PersonRegistration(SenatConnector.Source, id, IsPrimary: true) : null, mapped.OfficialId);
    }
}
