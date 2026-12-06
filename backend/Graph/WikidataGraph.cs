using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<bool> HasCurrentBiographySnapshotAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'biographies'})
            WHERE size(state.currentDocumentIds) > 0
            RETURN state.id
            """, null, write: false, token);
        return rows.Count != 0;
    }

    private static string PrepareWikidataProjection(string? payload, Dictionary<string, object?> parameters)
    {
        var snapshot = payload is null ? null : JsonSerializer.Deserialize<WikidataSnapshot>(payload);
        parameters["biographyUrl"] = snapshot?.BiographyUrl;
        parameters["revision"] = snapshot?.Revision;
        parameters["rows"] = snapshot?.Statements.Select(statement => new Dictionary<string, object?>
        {
            ["id"] = $"wikidata:{statement.Id}", ["property"] = statement.Property, ["valueQid"] = statement.ValueQid,
            ["rank"] = statement.Rank, ["locator"] = statement.Locator,
            ["starts"] = JsonSerializer.Serialize(statement.StartsAt), ["ends"] = JsonSerializer.Serialize(statement.EndsAt),
            ["degrees"] = statement.Degrees.ToArray(), ["references"] = JsonSerializer.Serialize(statement.References)
        }).ToArray() ?? [];

        return """
            OPTIONAL MATCH (person:Person {id: collection.personId})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND EXISTS {
                    MATCH (state:SourceState {id: 'biographies'})
                    MATCH (person)-[:HELD]->(:Position)-[:SUPPORTED_BY]->(biography:SourceDocument {url: $biographyUrl})
                    WHERE biography.id IN state.currentDocumentIds
                }
            WITH person, document, split(collection.id, ':')[1] AS qid,
                CASE WHEN person IS NULL THEN [] ELSE [row IN $rows WHERE NOT EXISTS {
                    MATCH (:Withdrawal {id: row.id})
                }] END AS eligible
            CALL (qid, eligible) {
                MATCH (removed:WikidataCandidate {qid: qid})
                WHERE NOT removed.id IN [row IN eligible | row.id]
                DETACH DELETE removed
            }
            UNWIND eligible AS row
            MERGE (candidate:WikidataCandidate {id: row.id})
            SET candidate.qid = qid, candidate.property = row.property, candidate.valueQid = row.valueQid,
                candidate.rank = row.rank, candidate.status = 'needs-review'
            MERGE (person)-[:HAS_CANDIDATE]->(candidate)
            MERGE (candidate)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator, proof.revision = $revision, proof.starts = row.starts, proof.ends = row.ends,
                proof.degrees = row.degrees, proof.references = row.references
            WITH candidate, document
            MATCH (candidate)-[old:SUPPORTED_BY]->(prior:SourceDocument {connector: 'wikidata'})
            WHERE prior <> document
            DELETE old
            """;
    }

    public async Task CompleteInternalImportAsync(
        string source, string runId, string[] documentIds, int candidates, string now, CancellationToken token)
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
            WITH DISTINCT state, run
            SET state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null,
                state.internalOnly = true, run.finishedAt = $now, run.status = 'succeeded',
                run.received = $candidates, run.valid = $candidates, run.unresolved = $candidates,
                run.rejected = 0, run.duplicates = 0
            RETURN run.id AS id
            """,
            new { source, runId, now, documentIds, candidates },
            write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"La collecte {source} a perdu son verrou.");
        }
    }
}
