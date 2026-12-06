using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WritePreventionAsync(
        string source, string runId, IReadOnlyList<PreventionFact> facts, CancellationToken token)
    {
        var label = source == EthicsConnector.Source ? "EthicsOpinion" : "Recusal";
        foreach (var group in facts.GroupBy(fact => fact.Document.Id))
        {
            var document = group.First().Document;
            await WriteDocumentAsync(source, runId, document, token);
            foreach (var batch in group.Chunk(250))
            {
                await WriteOwnedAsync(runId, document.Id,
                    $$"""
                    MATCH (document:SourceDocument {id: $documentId})
                    UNWIND $rows AS row
                    MERGE (fact:{{label}} {id: row.id})
                    MERGE (fact)-[proof:SUPPORTED_BY]->(document)
                    SET proof += row
                    """,
                    new Dictionary<string, object?>
                    {
                        ["rows"] = batch.Select(fact => new Dictionary<string, object?>
                        {
                            ["id"] = fact.Id, ["number"] = fact.Number, ["title"] = fact.Title,
                            ["date"] = fact.Date, ["locator"] = fact.Locator, ["referenceUrl"] = fact.ReferenceUrl,
                            ["outcome"] = fact.Outcome, ["scope"] = fact.Scope, ["transferTo"] = fact.TransferTo,
                            ["effectiveAt"] = fact.EffectiveAt
                        }).ToArray()
                    }, token, source);
            }
        }
    }

    public async Task CompletePreventionAsync(
        string source, string runId, IReadOnlyList<PreventionFact> facts, string version, bool unchanged, string now,
        CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId})
            UNWIND $documentIds AS documentId
            MATCH (document:SourceDocument {id: documentId})
            MERGE (run)-[:USED]->(document)
            SET document.imported = true
            WITH state, run, collect(document.id) AS documents
            WHERE size(documents) = size($documentIds)
            SET state.publicReferenceIds = documents, state.collectionVersion = $version, state.records = $count,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null,
                run.finishedAt = $now, run.status = $status, run.received = $count, run.valid = $count,
                run.rejected = 0, run.unresolved = 0, run.duplicates = 0
            RETURN run.id AS id
            """,
            new
            {
                source, runId, documentIds = facts.Select(fact => fact.Document.Id).Distinct().ToArray(),
                version, now, status = unchanged ? "unchanged" : "succeeded", count = facts.Count
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"La publication de la source {source} a perdu son verrou.");
        }
    }

    public Task<Dictionary<string, object?>[]> PreventionAsync(string source, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            """
            MATCH (state:SourceState {id: $source})
            UNWIND state.publicReferenceIds AS sourceId
            MATCH (fact)-[proof:SUPPORTED_BY]->(document:SourceDocument {id: sourceId})
            WHERE (fact:EthicsOpinion OR fact:Recusal) AND NOT EXISTS { MATCH (:Withdrawal {id: fact.id}) }
            RETURN proof {.*, sources: [document {.*, locator: proof.locator, recordUrl: proof.referenceUrl,
                nature: CASE WHEN fact:EthicsOpinion THEN 'ethics-opinion' ELSE 'recusal' END}]} AS data
            ORDER BY data.date DESC, data.id SKIP $skip LIMIT $limit
            """, new { source, skip, limit }, token);
}
