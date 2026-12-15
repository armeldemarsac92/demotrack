using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed record LobbyingCoverage(int Declarants, int Exercises, int Activities, int Clients, string? LastModified);

internal sealed class LobbyingImport(
    LobbyingConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<LobbyingImport> logger)
{
    private const string Source = LobbyingConnector.Source;

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var snapshot = await connector.ReadAsync(token);
            var previous = (lease.AcceptedDocumentId ?? lease.CurrentDocumentId) is { } previousId
                ? await graph.LobbyingCoverageAsync(previousId, token)
                : null;
            LobbyingCoverage coverage;
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                coverage = Validate(snapshot, previous, lease.LatestObservedExportLastModified ?? previous?.LastModified, token);
            }

            var document = snapshot.Document with
            {
                PublishedAt = snapshot.ExportLastModified?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
            var unchanged = document.Id == lease.AcceptedDocumentId;
            if (!unchanged && document.Id != lease.CurrentDocumentId)
            {
                await graph.WriteLobbyingAsync(runId, document, snapshot.Organizations, coverage, token);
            }

            var duplicates = snapshot.Organizations.Count - coverage.Declarants;
            await graph.AcceptLobbyingSnapshotAsync(runId, document, unchanged, clock.GetUtcNow().ToString("O"),
                snapshot.Organizations.Count, duplicates, coverage, token);
            ImportRunner.Count(Source, "received", snapshot.Organizations.Count);
            ImportRunner.Count(Source, "duplicate_identity", duplicates);
            ImportRunner.Count(Source, "activities", coverage.Activities);
            logger.LogInformation(
                "Import {Source} {ImportId}. {Publications} publications, {Declarants} déclarants, {Exercises} exercices, {Activities} fiches, {Clients} mentions de clients, export inchangé {Unchanged}",
                Source, runId, snapshot.Organizations.Count, coverage.Declarants, coverage.Exercises, coverage.Activities,
                coverage.Clients, unchanged);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");

    private static LobbyingCoverage Validate(LobbyingSnapshot snapshot, LobbyingCoverage? previous,
        string? previousLastModified, CancellationToken token)
    {
        var declarants = new HashSet<string>(StringComparer.Ordinal);
        var exercises = new HashSet<(string Declarant, long Exercise)>();
        var activities = new HashSet<(string Declarant, string Activity)>();
        var clients = new HashSet<(string Declarant, string Client)>();
        foreach (var declarant in snapshot.Organizations)
        {
            token.ThrowIfCancellationRequested();
            var declarantId = LobbyingConnector.OrganizationId(declarant.IdentifierType, declarant.Identifier);
            declarants.Add(declarantId);
            foreach (var client in declarant.Clients)
            {
                if (!clients.Add((declarantId, LobbyingConnector.OrganizationId(client.IdentifierType, client.Identifier))))
                {
                    throw new InvalidDataException("Le répertoire HATVP déclare plusieurs mentions pour un même client.");
                }
            }

            foreach (var exercise in declarant.Exercises)
            {
                if (!exercises.Add((declarantId, exercise.Identifier)) ||
                    exercise.Activities.Any(activity => !activities.Add((declarantId, activity.Identifier))))
                {
                    throw new InvalidDataException("Le répertoire HATVP contient un identifiant d’exercice ou de fiche répété.");
                }
            }
        }

        var lastModified = snapshot.ExportLastModified?.ToString("O", CultureInfo.InvariantCulture);
        if (declarants.Count < Math.Max(3_300, (previous?.Declarants ?? 0) * 0.8) ||
            exercises.Count < Math.Max(19_500, (previous?.Exercises ?? 0) * 0.8) ||
            activities.Count < Math.Max(90_000, (previous?.Activities ?? 0) * 0.8) ||
            clients.Count < Math.Max(18_000, (previous?.Clients ?? 0) * 0.8) ||
            (snapshot.ExportLastModified is { } current &&
                DateTimeOffset.TryParse(previousLastModified, CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var previousDate) && current < previousDate))
        {
            throw new InvalidDataException("La couverture ou la fraîcheur de l’export du répertoire HATVP est anormale.");
        }

        return new LobbyingCoverage(declarants.Count, exercises.Count, activities.Count, clients.Count,
            lastModified ?? previousLastModified);
    }
}
