using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record SourceLease(
    string? CurrentDocumentId, string? PublishedAt, long Organizations, long Positions, long Links, long Records,
    string? ExportLastModified, string? CollectionVersion);

internal sealed partial class GraphStore
{
    public async Task<SourceLease?> AcquireAsync(
        string source, string runId, string now, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(
            """
            MERGE (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner IS NULL OR state.leaseUntil < datetime()
            OPTIONAL MATCH (previous:ImportRun {id: state.owner})
            FOREACH (_ IN CASE WHEN previous IS NULL THEN [] ELSE [1] END |
                SET previous.status = 'abandoned', previous.finishedAt = $now)
            SET state.owner = $runId, state.leaseUntil = datetime() + duration({minutes: $leaseMinutes})
            CREATE (:ImportRun {id: $runId, source: $source, startedAt: $now, status: 'running'})
            RETURN state.currentDocumentId AS documentId, state.publishedAt AS publishedAt,
                coalesce(state.organizations, 0) AS organizations,
                coalesce(state.positions, 0) AS positions, coalesce(state.hierarchyLinks, 0) AS links,
                coalesce(state.records, 0) AS records, state.exportLastModified AS lastModified,
                state.collectionVersion AS collectionVersion
            """,
            new { source, runId, now, leaseMinutes = source is "jorf" or "recusals" ? 30 : 15 }, write: true, cancellationToken);
        if (result.Count == 0)
        {
            return null;
        }

        var row = result[0];
        return new SourceLease(row["documentId"] as string, row["publishedAt"] as string,
            (long)row["organizations"], (long)row["positions"], (long)row["links"], (long)row["records"],
            row["lastModified"] as string, row["collectionVersion"] as string);
    }

    public async Task WriteDilaAsync(string runId, DilaSnapshot snapshot, CancellationToken cancellationToken)
    {
        var document = snapshot.Document;
        await WriteDocumentAsync(DilaConnector.Source, runId, document, cancellationToken);

        foreach (var batch in snapshot.Organizations.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MERGE (organization:Organization {id: row.id})
                MERGE (record:OrganizationRecord {id: row.id + ':' + $documentId})
                SET record += row, record.id = row.id + ':' + $documentId,
                    record.documentId = $documentId, record.organizationId = row.id
                MERGE (organization)-[:DESCRIBED_BY]->(record)
                MERGE (record)-[:SUPPORTED_BY]->(document)
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(row => new Dictionary<string, object?>
                    {
                        ["id"] = row.Id, ["externalId"] = row.ExternalId, ["name"] = row.Name,
                        ["type"] = row.Type, ["acronym"] = row.Acronym, ["mission"] = row.Mission,
                        ["website"] = row.Website, ["siren"] = row.Siren, ["formerNames"] = row.FormerNames,
                        ["recordUrl"] = row.RecordUrl, ["locator"] = row.Locator, ["isDirectory"] = row.IsDirectory,
                        ["searchName"] = $"{row.Name} {row.Acronym} {row.Siren} {string.Join(' ', row.FormerNames)}"
                    }).ToArray()
                }, cancellationToken);
        }

        foreach (var batch in snapshot.Positions.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MATCH (organization:Organization {id: row.organizationId})
                WHERE none(id IN [row.personId, row.id] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                MERGE (person:Person {id: row.personId})
                ON CREATE SET person.name = row.givenName + ' ' + row.familyName,
                    person.givenName = row.givenName, person.familyName = row.familyName,
                    person.searchName = row.givenName + ' ' + row.familyName + ' ' + row.familyName + ' ' + row.givenName,
                    person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
                MERGE (position:Position {id: row.id})
                SET position.title = row.title, position.status = 'observed'
                REMOVE position.sector
                MERGE (person)-[:HELD]->(position)
                MERGE (position)-[:AT]->(organization)
                MERGE (position)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.nature = 'observed', proof.references = row.references
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(row => new Dictionary<string, object?>
                    {
                        ["id"] = row.Id, ["personId"] = row.PersonId, ["givenName"] = row.GivenName,
                        ["familyName"] = row.FamilyName, ["title"] = row.Title,
                        ["organizationId"] = row.OrganizationId, ["locator"] = row.Locator,
                        ["references"] = row.OfficialReferences
                    }).ToArray()
                }, cancellationToken, allowEmpty: true);
        }

        foreach (var batch in snapshot.Hierarchy.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                UNWIND $rows AS row
                MATCH (child:Organization {id: row.childId}), (parent:Organization {id: row.parentId})
                MERGE (child)-[relation:PART_OF {documentId: $documentId}]->(parent)
                SET relation.locator = row.locator, relation.isDirectoryGrouping = row.isDirectoryGrouping
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(row => new Dictionary<string, object?>
                    {
                        ["childId"] = row.ChildId, ["parentId"] = row.ParentId, ["locator"] = row.Locator,
                        ["isDirectoryGrouping"] = row.IsDirectoryGrouping
                    }).ToArray()
                }, cancellationToken);
        }
    }

    private async Task WriteOwnedAsync(
        string runId, string documentId, string write, Dictionary<string, object?> parameters,
        CancellationToken cancellationToken, string source = DilaConnector.Source, bool allowEmpty = false)
    {
        parameters["runId"] = runId;
        parameters["documentId"] = documentId;
        parameters["source"] = source;
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            SET state.leaseUntil = datetime() + duration('PT15M')
            WITH state
            CALL () {
            """ + "\n" + write + "\nRETURN count(*) AS written\n}\nRETURN written",
            parameters, write: true, cancellationToken);
        if (rows.Count == 0 || (!allowEmpty && (long)rows.Single()["written"] == 0))
        {
            throw new InvalidOperationException($"Le lot de la source {source} n’a pas été écrit.");
        }
    }

    public async Task CompleteDilaAsync(
        string runId, DilaSnapshot snapshot, bool unchanged, string now, CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'dila'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            SET state.currentDocumentId = document.id, state.publishedAt = document.publishedAt,
                state.organizations = $organizations, state.positions = $positions, state.hierarchyLinks = $hierarchyLinks,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null
            SET run.finishedAt = $now, run.status = $status, run.publishedAt = document.publishedAt,
                run.received = $received, run.valid = $valid, run.rejected = $rejected, run.unresolved = $positions,
                run.duplicates = $duplicates
            MERGE (run)-[:USED]->(document)
            SET document.imported = true
            RETURN run.id AS id
            """,
            new
            {
                runId, documentId = snapshot.Document.Id, now, status = unchanged ? "unchanged" : "succeeded",
                received = snapshot.Received, rejected = snapshot.Rejected, duplicates = snapshot.Duplicates,
                organizations = snapshot.Organizations.Count, positions = snapshot.Positions.Count,
                hierarchyLinks = snapshot.Hierarchy.Count,
                valid = snapshot.Organizations.Count + snapshot.Positions.Count + snapshot.Hierarchy.Count
            }, write: true, cancellationToken);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication DILA a perdu son verrou.");
        }
    }

    public async Task FailAsync(
        string source, string runId, string status, string reason, string now, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source}), (run:ImportRun {id: $runId})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state, run WHERE state.owner = $runId
            SET state.owner = null, state.leaseUntil = null, run.status = $status,
                run.errorCategory = $reason, run.finishedAt = $now
            """, new { source, runId, status, reason, now }, write: true, cancellationToken);
    }
}
