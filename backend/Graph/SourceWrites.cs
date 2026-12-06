using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<bool> HasCurrentSourceAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            "MATCH (state:SourceState {id: $source}) WHERE state.currentDocumentId IS NOT NULL RETURN state.id",
            new { source }, write: false, token);
        return rows.Count > 0;
    }

    public Task WriteDocumentAsync(string source, string runId, SourceDocument document, CancellationToken token) =>
        WriteOwnedAsync(runId, document.Id,
            """
            MERGE (document:SourceDocument {id: $documentId})
            ON CREATE SET document += $properties, document.connector = $source
            """,
            new Dictionary<string, object?>
            {
                ["properties"] = new Dictionary<string, object?>
                {
                    ["producer"] = document.Producer, ["dataset"] = document.Dataset,
                    ["externalId"] = document.ExternalId, ["url"] = document.Url,
                    ["title"] = document.Title, ["collectedAt"] = document.CollectedAt,
                    ["publishedAt"] = document.PublishedAt, ["filename"] = document.Filename,
                    ["license"] = document.License, ["sha256"] = document.Sha256
                }
            }, token, source);

    private async Task CompleteSnapshotAsync(string source, string runId, SourceDocument document, bool unchanged,
        string now, Dictionary<string, object?> counts, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            SET state.currentDocumentId = document.id, state.publishedAt = document.publishedAt,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null,
                state.records = $counts.valid, run.finishedAt = $now, run.status = $status,
                run.publishedAt = document.publishedAt, document.imported = true
            SET run += $counts
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """,
            new
            {
                source, runId, documentId = document.Id, now, counts, status = unchanged ? "unchanged" : "succeeded"
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"La publication de la source {source} a perdu son verrou.");
        }
    }
}
