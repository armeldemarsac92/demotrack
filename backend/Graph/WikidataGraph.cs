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

    public async Task WriteWikidataCandidatesAsync(string runId, WikidataSnapshot snapshot, CancellationToken token)
    {
        const string source = WikidataConnector.Source;
        await WriteDocumentAsync(source, runId, snapshot.Document, token);
        if (snapshot.Statements.Count == 0)
        {
            return;
        }

        await WriteOwnedAsync(runId, snapshot.Document.Id,
            """
            MATCH (person:Person {id: $personId})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND EXISTS {
                    MATCH (state:SourceState {id: 'biographies'})
                    MATCH (person)-[:HELD]->(:Position)-[:SUPPORTED_BY]->(biography:SourceDocument {url: $biographyUrl})
                    WHERE biography.id IN state.currentDocumentIds
                }
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            WITH person, document, row WHERE NOT EXISTS {
                MATCH (tombstone:Withdrawal {id: row.id}) WHERE tombstone.purgedAt IS NOT NULL
            }
            MERGE (candidate:WikidataCandidate {id: row.id})
            SET candidate.qid = $qid, candidate.property = row.property, candidate.valueQid = row.valueQid,
                candidate.rank = row.rank, candidate.status = 'needs-review'
            MERGE (person)-[:HAS_CANDIDATE]->(candidate)
            MERGE (candidate)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator, proof.starts = row.starts, proof.ends = row.ends,
                proof.degrees = row.degrees, proof.references = row.references
            """,
            new Dictionary<string, object?>
            {
                ["personId"] = $"biographies:person:{snapshot.BiographyId}", ["qid"] = snapshot.Qid,
                ["biographyUrl"] = snapshot.BiographyUrl,
                ["rows"] = snapshot.Statements.Select(statement => new Dictionary<string, object?>
                {
                    ["id"] = $"wikidata:{statement.Id}", ["property"] = statement.Property,
                    ["valueQid"] = statement.ValueQid, ["rank"] = statement.Rank, ["locator"] = statement.Locator,
                    ["starts"] = JsonSerializer.Serialize(statement.StartsAt), ["ends"] = JsonSerializer.Serialize(statement.EndsAt),
                    ["degrees"] = statement.Degrees.ToArray(), ["references"] = JsonSerializer.Serialize(statement.References)
                }).ToArray()
            }, token, source, allowEmpty: true);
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
