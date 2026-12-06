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
            var collection = await connector.ReadAsync(path, token);
            var versions = collection.Profiles.Select(profile =>
            {
                var fingerprint = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        projection = 3, profile.Id, profile.GivenName, profile.FamilyName, profile.UpdatedAt,
                        profile.Positions, Document = profile.Document with { Id = "", CollectedAt = "" }
                    });
                var version = Convert.ToHexStringLower(SHA256.HashData(fingerprint));
                return profile with { Document = profile.Document with { Id = $"biographies:{version}" } };
            }).ToArray();
            var versionBytes = JsonSerializer.SerializeToUtf8Bytes(versions.Select(profile => profile.Document.Id)
                .Order(StringComparer.Ordinal));
            var version = Convert.ToHexStringLower(SHA256.HashData(versionBytes));
            var now = clock.GetUtcNow().ToString("O");
            var document = new SourceDocument($"biographies:collection:{version}", "Demotrack",
                "Notices biographiques institutionnelles", version, "", "Collection de notices biographiques", now,
                null, "", "", version);
            var unchanged = document.Id == lease.AcceptedDocumentId && version == lease.AcceptedCollectionVersion;
            if (!unchanged)
            {
                foreach (var profile in versions)
                {
                    await graph.WriteBiographyAsync(runId, profile, token);
                }
                await graph.WriteBiographyCollectionAsync(runId, document, versions, token);
            }

            await RefreshSenateTargetsAsync(runId, token);
            await graph.AcceptBiographySnapshotAsync(runId, document, collection, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "valid", versions.Length);
            logger.LogInformation("Import {Source} {ImportId}. {Profiles} notices et {Positions} fonctions vérifiées",
                Source, runId, versions.Length, versions.Sum(profile => profile.Positions.Count));
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");

    private async Task RefreshSenateTargetsAsync(string runId, CancellationToken token)
    {
        var actors = await graph.StartSenateBiographyDiscoveryAsync(runId, clock.GetUtcNow().ToString("O"), token);
        if (actors.Count == 0)
        {
            return;
        }

        try
        {
            await foreach (var result in connector.ReadSenateTargetsAsync(actors, token))
            {
                await graph.WriteSenateBiographyTargetAsync(runId, result, token);
                ImportRunner.Count(Source, "senate_" + result.Status, 1);
            }
        }
        catch (Exception exception) when (BiographyConnector.IsDiscoveryFailure(exception, token))
        {
            ImportRunner.Count(Source, "senate_discovery_unavailable", 1);
            logger.LogWarning("Découverte de notices du Sénat indisponible pour l’import {ImportId} ({ErrorType}).",
                runId, exception.GetType().Name);
        }
    }
}
