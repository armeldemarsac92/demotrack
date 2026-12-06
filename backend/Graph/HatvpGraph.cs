using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WriteHatvpAsync(
        string runId, SourceDocument document, MappedDeclaration[] declarations, CancellationToken token)
    {
        const string source = HatvpConnector.Source;
        await WriteDocumentAsync(source, runId, document, token);
        foreach (var batch in declarations.Chunk(250))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                WITH document, row WHERE none(id IN [row.personId, row.id] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                MERGE (person:Person {id: row.personId})
                ON CREATE SET person.name = row.name, person.searchName = row.name,
                    person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
                MERGE (declaration:Declaration {id: row.id})
                ON CREATE SET declaration.externalId = row.externalId, declaration.version = row.version
                MERGE (person)-[:DECLARED]->(declaration)
                MERGE (declaration)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.filedAt = row.filedAt
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(declaration => new Dictionary<string, object?>
                    {
                        ["id"] = declaration.Id, ["personId"] = declaration.PersonId, ["name"] = declaration.Name,
                        ["externalId"] = declaration.ExternalId, ["version"] = declaration.Version,
                        ["filedAt"] = declaration.FiledAt, ["locator"] = declaration.Locator
                    }).ToArray()
                }, token, source, allowEmpty: true);
        }

        var records = declarations.SelectMany(declaration => declaration.Positions.Select(position =>
            new Dictionary<string, object?>
            {
                ["id"] = position.Id, ["personId"] = declaration.PersonId, ["declarationId"] = declaration.Id,
                ["externalId"] = declaration.ExternalId, ["version"] = declaration.Version, ["filedAt"] = declaration.FiledAt,
                ["organizationId"] = position.OrganizationId, ["name"] = position.OrganizationName,
                ["title"] = position.Title, ["sector"] = position.Sector, ["kind"] = position.Kind,
                ["startDate"] = position.StartDate, ["startPrecision"] = position.StartPrecision,
                ["endDate"] = position.EndDate, ["endPrecision"] = position.EndPrecision,
                ["dateConflict"] = position.DateConflict, ["locator"] = position.Locator
            }));
        foreach (var batch in records.Chunk(250))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MATCH (person:Person {id: row.personId}), (declaration:Declaration {id: row.declarationId})
                WHERE NOT EXISTS { MATCH (tombstone:Withdrawal {id: row.id}) WHERE tombstone.purgedAt IS NOT NULL }
                MERGE (organization:Organization {id: row.organizationId})
                MERGE (record:OrganizationRecord {id: row.organizationId + ':' + $documentId})
                ON CREATE SET record.documentId = $documentId, record.organizationId = row.organizationId,
                    record.name = row.name, record.searchName = row.name, record.type = 'Organisme déclaré'
                MERGE (organization)-[:DESCRIBED_BY]->(record)
                MERGE (record)-[recordProof:SUPPORTED_BY {positionId: row.id}]->(document)
                SET recordProof.locator = row.locator, recordProof.externalId = row.externalId,
                    recordProof.version = row.version, recordProof.filedAt = row.filedAt, recordProof.nature = 'declaration'
                MERGE (position:Position {id: row.id})
                ON CREATE SET position.title = row.title, position.sector = row.sector, position.kind = row.kind,
                    position.status = 'declared', position.startDate = row.startDate,
                    position.startPrecision = row.startPrecision, position.endDate = row.endDate,
                    position.endPrecision = row.endPrecision, position.dateConflict = row.dateConflict
                MERGE (person)-[:HELD]->(position)
                MERGE (position)-[:AT]->(organization)
                MERGE (position)-[:DECLARED_IN]->(declaration)
                MERGE (position)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.externalId = row.externalId, proof.version = row.version,
                    proof.filedAt = row.filedAt, proof.nature = 'declaration'
                """, new Dictionary<string, object?> { ["rows"] = batch }, token, source, allowEmpty: true);
        }
    }

    public async Task CompleteHatvpAsync(string runId, HatvpSnapshot snapshot, bool unchanged, int positions,
        int contradictions, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'hatvp'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            SET state.currentDocumentId = document.id, state.publishedAt = $exportDate,
                state.exportLastModified = coalesce($lastModified, state.exportLastModified),
                state.records = $valid, state.positions = $positions, state.lastSuccessfulAt = $now,
                state.owner = null, state.leaseUntil = null
            SET run.finishedAt = $now, run.status = $status, run.publishedAt = $exportDate,
                run.received = $received, run.valid = $valid, run.rejected = $rejected, run.excluded = $excluded,
                run.unresolved = $valid, run.duplicates = $duplicates, run.contradictions = $contradictions
            MERGE (run)-[:USED]->(document)
            SET document.imported = true, document.exportLastModified = coalesce($lastModified, document.exportLastModified)
            RETURN run.id AS id
            """,
            new
            {
                runId, documentId = snapshot.Document.Id, now, status = unchanged ? "unchanged" : "succeeded",
                exportDate = snapshot.ExportLastModified?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                lastModified = snapshot.ExportLastModified?.ToString("O", CultureInfo.InvariantCulture),
                received = snapshot.Received, rejected = snapshot.Rejected, excluded = snapshot.Excluded,
                duplicates = snapshot.Duplicates, valid = snapshot.Declarations.Count, positions, contradictions
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication HATVP a perdu son verrou.");
        }
    }
}
