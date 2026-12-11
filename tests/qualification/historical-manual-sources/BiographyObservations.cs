using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class BiographyObservations(BiographyConnector connector, TimeProvider clock) : ISourceConnector
{
    public string SourceKey => BiographyConnector.Source;

    public Task<ObservationSnapshot> ReadAsync(CancellationToken token) =>
        ReadAsync(Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath), token);

    public async Task<ObservationSnapshot> ReadAsync(string manifestPath, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var collection = await connector.ReadAsync(manifestPath, token, includeOrganizationAttestations: false);
        return CanonicalBiographyObservations.Build(SourceKey, collection, collectedAt, "Demotrack",
            "Collection des notices biographiques sélectionnées dans le manifeste", url: "", license: "", token);
    }
}
