namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static readonly string[] EmployerCandidateSources = [.. BiographySources, "hatvp"];
    private const int EmployerCandidateMaxBatchSize = 1_000;
    private const int EmployerCandidateRetryDays = 30;
    private const int EmployerCandidateMaxEmptyAttempts = 3;

    private static string EmployerRecords => $$"""
        MATCH (state:SourceState)
        WHERE state.id IN $sources
        UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS activeDocumentId
        MATCH (document:SourceDocument {id: activeDocumentId}),
            (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
        WHERE document.connector = state.id AND record.siren IS NULL
            AND NOT EXISTS {
                MATCH (record)-[recordProof:SUPPORTED_BY]->(document)
                WHERE recordProof.attestedSiren IS NOT NULL AND {{DocumentedSirenProof}}
            }
        MATCH (record)-[recordProof:SUPPORTED_BY]->(document)
        WITH document, organization, record, recordProof, trim(record.name) AS name
        WHERE size(name) >= 3 AND size(name) <= 180
        WITH document, organization, record, recordProof, toLower(name) AS key, name

        """;

    private static string VisibleEmployerRecord => $$"""
        EXISTS {
            MATCH (person:Person)-[:HELD]->(position:Position {id: recordProof.positionId})-[relation:AT]->(organization)
            MATCH (position)-[proof:SUPPORTED_BY]->(document)
            WHERE {{VisiblePosition}} AND (
                document.connector <> 'hatvp' AND coalesce(proof.sector, position.sector) = 'private'
                OR document.connector = 'hatvp' AND coalesce(proof.sector, position.sector) IS NULL
                    AND position.kind IN ['professional', 'consulting', 'management']
            )
        }
        """;

    public async Task<(string Key, string Name)[]> EmployerNamesToCheckAsync(
        int batchSize, string stageId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            EmployerRecords +
            $$"""
            WHERE {{VisibleEmployerRecord}}
            WITH DISTINCT key, name, organization, record, document
            WITH key, min(name) AS name, count(DISTINCT organization) AS mentions,
                collect({record: record, document: document}) AS evidence
            OPTIONAL MATCH (candidate:EmployerCandidateSearch {id: key})
            CALL (candidate, evidence) {
                WITH candidate, evidence WHERE candidate.checkedAt IS NOT NULL
                UNWIND evidence AS item
                WITH candidate, item.record AS record, item.document AS evidenceDocument
                WHERE NOT EXISTS { MATCH (record)-[:HAS_IDENTIFIER_CANDIDATES]->(candidate) }
                MERGE (record)-[:HAS_IDENTIFIER_CANDIDATES]->(candidate)
                MERGE (candidate)-[:BASED_ON]->(evidenceDocument)
            }
            WITH key, name, mentions, evidence, candidate, datetime(candidate.checkedAt) AS checkedAt
            WHERE checkedAt IS NULL OR (
                size(coalesce(candidate.sirens, [])) = 0
                AND coalesce(candidate.emptyAttempts, 1) < $maxEmptyAttempts
                AND checkedAt <= datetime() - duration({days: $retryDays})
            )
            WITH key, name, mentions, evidence, checkedAt
            ORDER BY checkedAt IS NULL, checkedAt, mentions DESC, key LIMIT $limit
            MERGE (search:EmployerCandidateSearch {id: key})
            ON CREATE SET search.status = 'pending'
            SET search.pendingStageId = $stageId
            WITH search, key, name, mentions, evidence, checkedAt
            UNWIND evidence AS item
            WITH search, key, name, mentions, checkedAt, item.record AS record, item.document AS document
            MERGE (record)-[:HAS_IDENTIFIER_CANDIDATES]->(search)
            MERGE (search)-[:BASED_ON]->(document)
            WITH DISTINCT key, name, mentions, checkedAt
            RETURN key, name ORDER BY checkedAt IS NULL, checkedAt, mentions DESC, key
            """, new
            {
                sources = EmployerCandidateSources,
                maxEmptyAttempts = EmployerCandidateMaxEmptyAttempts,
                retryDays = EmployerCandidateRetryDays,
                limit = Math.Clamp(batchSize, 1, EmployerCandidateMaxBatchSize),
                stageId
            }, write: true, token);
        return rows.Select(row => ((string)row["key"], (string)row["name"])).ToArray();
    }

    public async Task RecordEmployerCandidatesAsync(
        string key, string stageId, string url, string[] sirens, string now, CancellationToken token)
    {
        // Lock the search before checking whether a new batch superseded it.
        await ExecuteAsync(
            """
            MATCH (search:EmployerCandidateSearch {id: $key})
            SET search.pendingStageId = search.pendingStageId
            WITH search WHERE search.pendingStageId = $stageId
            SET search.emptyAttempts = CASE
                    WHEN size($sirens) > 0 THEN 0
                    ELSE coalesce(search.emptyAttempts, CASE WHEN search.checkedAt IS NULL THEN 0 ELSE 1 END) + 1
                END,
                search.checkedAt = $now, search.providerUrl = $url, search.sirens = $sirens,
                search.status = CASE WHEN size($sirens) = 0 THEN 'no-match' ELSE 'unresolved' END
            REMOVE search.pendingStageId
            """, new { key, stageId, url, sirens, now }, write: true, token);
    }
}
