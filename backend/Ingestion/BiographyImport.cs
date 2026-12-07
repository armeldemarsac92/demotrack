using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class BiographyImport(
    BiographyConnector connector, EcologieBiographyConnector ecologie, BercyBiographyConnector bercy,
    GraphStore graph, ImportRunner runner,
    TimeProvider clock, ILogger<BiographyImport> logger)
{
    private const string Source = BiographyConnector.Source;

    public Task<bool> RunAsync(string path, CancellationToken cancellationToken) =>
        ImportAsync(Source, token => connector.ReadAsync(path, token), cancellationToken);

    public Task<bool> RunEcologieAsync(CancellationToken cancellationToken) =>
        ImportAsync(EcologieBiographyConnector.Source, ecologie.ReadAsync, cancellationToken);

    public Task<bool> RunBercyAsync(CancellationToken cancellationToken) =>
        ImportAsync(BercyBiographyConnector.Source, bercy.ReadAsync, cancellationToken);

    private Task<bool> ImportAsync(string source, Func<CancellationToken, Task<BiographyCollection>> read,
        CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            using var activity = Telemetry.Activities.StartActivity("biography.extract");
            activity?.SetTag("source", source);
            var collection = await read(token);
            if (source == EcologieBiographyConnector.Source && await graph.WouldLoseBiographyPositionsAsync(source,
                collection.Profiles.Where(profile => profile.Positions.Count == 0).Select(profile => profile.Id).ToArray(), token))
            {
                throw new InvalidDataException("Une notice toujours en ligne n’a plus de fonction lisible.");
            }
            if (source == BercyBiographyConnector.Source)
            {
                await graph.ValidateBercySnapshotAsync(lease.AcceptedDocumentId, collection.Profiles, token);
            }
            var versions = collection.Profiles.Select(profile =>
            {
                var fingerprint = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        projection = source switch
                        {
                            EcologieBiographyConnector.Source => 5,
                            BercyBiographyConnector.Source => 4,
                            _ => 3
                        },
                        profile.Id, profile.GivenName, profile.FamilyName, profile.UpdatedAt,
                        Positions = profile.Positions.Select(position => position.OrganizationAttestation is { } attestation
                            ? position with
                            {
                                OrganizationAttestation = attestation with
                                {
                                    Sources = attestation.Sources.Select(evidence => evidence with
                                    {
                                        Document = evidence.Document with { CollectedAt = "" }
                                    }).ToArray()
                                }
                            }
                            : position),
                        Document = profile.Document with { Id = "", CollectedAt = "" }
                    });
                var version = Convert.ToHexStringLower(SHA256.HashData(fingerprint));
                return profile with { Document = profile.Document with { Id = $"{source}:{version}" } };
            }).ToArray();
            var versionBytes = JsonSerializer.SerializeToUtf8Bytes(versions.Select(profile => profile.Document.Id)
                .Order(StringComparer.Ordinal));
            var version = Convert.ToHexStringLower(SHA256.HashData(versionBytes));
            var now = clock.GetUtcNow().ToString("O");
            var document = new SourceDocument($"{source}:collection:{version}", "Demotrack",
                "Notices biographiques institutionnelles", version, "", "Collection de notices biographiques", now,
                null, "", "", version);
            var unchanged = document.Id == lease.AcceptedDocumentId && version == lease.AcceptedCollectionVersion;
            if (!unchanged)
            {
                foreach (var profile in versions)
                {
                    await graph.WriteBiographyAsync(source, runId, profile, token);
                }
                await graph.WriteBiographyCollectionAsync(source, runId, document, versions, token);
            }

            if (source == Source)
                await RefreshSenateTargetsAsync(runId, token);
            await graph.AcceptBiographySnapshotAsync(source, runId, document, collection, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(source, "valid", versions.Length);
            logger.LogInformation("Import {Source} {ImportId}. {Profiles} notices et {Positions} fonctions vérifiées",
                source, runId, versions.Length, versions.Sum(profile => profile.Positions.Count));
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
