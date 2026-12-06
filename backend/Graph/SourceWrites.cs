using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private Task WriteDocumentAsync(string source, string runId, SourceDocument document, CancellationToken token) =>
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
}
