using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class BiographyImport(
    BiographyConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<BiographyImport> logger)
{
    private const string Source = BiographyConnector.Source;

    public Task<bool> RunAsync(string path, CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            using var activity = Telemetry.Activities.StartActivity("enrichment.biography");
            var profiles = await connector.ReadAsync(path, token);
            var versions = profiles.Select(profile =>
            {
                var fingerprint = JsonSerializer.SerializeToUtf8Bytes(
                    new { projection = 2, profile.Id, profile.GivenName, profile.FamilyName, profile.Positions, profile.Document.Sha256 });
                var version = Convert.ToHexStringLower(SHA256.HashData(fingerprint));
                return profile with { Document = profile.Document with { Id = $"biographies:{version}" } };
            }).ToArray();
            var versionBytes = JsonSerializer.SerializeToUtf8Bytes(versions.Select(profile => profile.Document.Id).Order());
            var version = Convert.ToHexStringLower(SHA256.HashData(versionBytes));
            var unchanged = version == lease.CollectionVersion;
            if (!unchanged)
            {
                foreach (var profile in versions)
                {
                    await graph.WriteBiographyAsync(runId, profile, token);
                }
            }

            await graph.CompleteBiographiesAsync(runId, versions, version, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "valid", profiles.Count);
            logger.LogInformation("Import {Source} {ImportId}. {Profiles} notices et {Positions} fonctions vérifiées",
                Source, runId, profiles.Count, profiles.Sum(profile => profile.Positions.Count));
            return unchanged;
        }, cancellationToken);
}
