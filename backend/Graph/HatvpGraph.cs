using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string VisibleHatvpMandate(string groupId, string positionId) => $$"""
        NOT EXISTS {
            MATCH (scope:Withdrawal {id: {{groupId}}})
            WHERE NOT {{positionId}} IN coalesce(scope.retainedMandateIds, [])
        }
        """;

    // The XML has no term ID. Keep exact sibling terms from the same filing visible
    // and withhold a new row that could be a correction to the withdrawn term.
    private const string WithdrawHatvpMandate = """
        CALL (targetId, withdrawal) {
            MATCH (position:Position {id: targetId, kind: 'elected_mandate'})
                -[:DECLARED_IN]->(declaration:Declaration)
            WHERE position.mandateGroupId IS NOT NULL
            MATCH (position)-[:SUPPORTED_BY]->(document:SourceDocument {connector: 'hatvp', imported: true})
            WITH position, declaration, document, withdrawal ORDER BY document.collectedAt DESC, document.id DESC LIMIT 1
            WITH position, withdrawal, COLLECT {
                MATCH (sibling:Position {kind: 'elected_mandate'})-[:DECLARED_IN]->(declaration)
                MATCH (sibling)-[:SUPPORTED_BY]->(document)
                WHERE sibling.mandateGroupId = position.mandateGroupId AND sibling <> position
                RETURN DISTINCT sibling.id
            } AS siblingIds
            MERGE (scope:Withdrawal {id: position.mandateGroupId})
            ON CREATE SET scope.createdAt = $now, scope.retainedMandateIds = siblingIds
            SET scope.retainedMandateIds = [siblingId IN scope.retainedMandateIds WHERE siblingId <> position.id],
                withdrawal.mandateGroupId = scope.id
            RETURN count(*) AS mandateScopes
        }
        """;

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
                SET proof.locator = row.locator, proof.filedAt = row.filedAt,
                    proof.publicTitle = row.publicTitle, proof.publicTitleLocator = row.publicTitleLocator,
                    proof.givenName = row.givenName, proof.familyName = row.familyName,
                    proof.mandateNameKey = row.mandateNameKey
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(declaration => new Dictionary<string, object?>
                    {
                        ["id"] = declaration.Id,
                        ["personId"] = declaration.PersonId,
                        ["name"] = declaration.Name,
                        ["givenName"] = declaration.GivenName,
                        ["familyName"] = declaration.FamilyName,
                        ["mandateNameKey"] = declaration.MandateNameKey,
                        ["externalId"] = declaration.ExternalId,
                        ["version"] = declaration.Version,
                        ["filedAt"] = declaration.FiledAt,
                        ["locator"] = declaration.Locator,
                        ["publicTitle"] = declaration.PublicTitle,
                        ["publicTitleLocator"] = declaration.PublicTitleLocator
                    }).ToArray()
                }, token, source, allowEmpty: true);
        }

        var records = declarations.SelectMany(declaration => declaration.Positions.Select(position =>
            new Dictionary<string, object?>
            {
                ["id"] = position.Id,
                ["legacyId"] = position.LegacyId,
                ["personId"] = declaration.PersonId,
                ["previousId"] = position.PreviousId,
                ["declarationId"] = declaration.Id,
                ["mandateGroupId"] = position.MandateGroupId,
                ["externalId"] = declaration.ExternalId,
                ["version"] = declaration.Version,
                ["filedAt"] = declaration.FiledAt,
                ["organizationId"] = position.OrganizationId,
                ["name"] = position.OrganizationName,
                ["municipalityCode"] = position.MunicipalityCode,
                ["municipalityCodeLocator"] = position.MunicipalityCodeLocator,
                ["municipalRoleLocator"] = position.MunicipalRoleLocator,
                ["title"] = position.Title,
                ["sector"] = position.Sector,
                ["kind"] = position.Kind,
                ["startDate"] = position.StartsAt?.Value,
                ["startPrecision"] = position.StartsAt?.Precision,
                ["endDate"] = position.EndsAt?.Value,
                ["endPrecision"] = position.EndsAt?.Precision,
                ["dateConflict"] = position.DateConflict,
                ["locator"] = position.Locator,
                ["declaredRetained"] = position.DeclaredRetained
            }));
        foreach (var batch in records.Chunk(250))
        {
            await WriteOwnedAsync(runId, document.Id,
                $$"""
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MATCH (person:Person {id: row.personId}), (declaration:Declaration {id: row.declarationId})
                WHERE none(id IN [candidate IN [row.id, row.legacyId, row.previousId] WHERE candidate IS NOT NULL] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                }) AND {{VisibleHatvpMandate("row.mandateGroupId", "row.id")}}
                MERGE (position:Position {id: row.id})
                ON CREATE SET position.title = row.title, position.sector = row.sector, position.kind = row.kind,
                    position.status = 'declared', position.startDate = row.startDate,
                    position.startPrecision = row.startPrecision, position.endDate = row.endDate,
                    position.endPrecision = row.endPrecision, position.dateConflict = row.dateConflict
                SET position.legacyId = row.legacyId, position.previousId = row.previousId
                FOREACH (_ IN CASE WHEN row.mandateGroupId IS NOT NULL THEN [1] ELSE [] END |
                    SET position.mandateGroupId = row.mandateGroupId
                    REMOVE position.sector
                )
                MERGE (person)-[:HELD]->(position)
                MERGE (position)-[:DECLARED_IN]->(declaration)
                MERGE (position)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = coalesce(row.municipalRoleLocator, row.locator),
                    proof.locators = CASE WHEN row.municipalRoleLocator IS NOT NULL
                        THEN [row.municipalRoleLocator, row.locator, row.municipalityCodeLocator] END,
                    proof.externalId = row.externalId, proof.version = row.version,
                    proof.filedAt = row.filedAt, proof.nature = 'declaration', proof.dateConflict = row.dateConflict,
                    proof.declaredRetained = row.declaredRetained
                FOREACH (_ IN CASE WHEN row.organizationId IS NOT NULL THEN [1] ELSE [] END |
                    MERGE (organization:Organization {id: row.organizationId})
                    MERGE (record:OrganizationRecord {id: row.organizationId + ':' + $documentId})
                    ON CREATE SET record.documentId = $documentId, record.organizationId = row.organizationId,
                        record.name = row.name, record.searchName = row.name,
                        record.type = CASE WHEN row.municipalityCode IS NOT NULL THEN 'Commune déclarée' ELSE 'Organisme déclaré' END,
                        record.municipalityCode = row.municipalityCode,
                        record.locators = CASE WHEN row.municipalityCode IS NOT NULL THEN [row.locator, row.municipalityCodeLocator] END
                    MERGE (organization)-[:DESCRIBED_BY]->(record)
                    MERGE (record)-[recordProof:SUPPORTED_BY {positionId: row.id}]->(document)
                    SET recordProof.locator = row.locator, recordProof.externalId = row.externalId,
                        recordProof.version = row.version, recordProof.filedAt = row.filedAt, recordProof.nature = 'declaration'
                    MERGE (position)-[:AT]->(organization)
                )
                """, new Dictionary<string, object?> { ["rows"] = batch }, token, source, allowEmpty: true);
        }
    }

    public Task AcceptHatvpSnapshotAsync(string runId, HatvpSnapshot snapshot, bool unchanged, int positions,
        int contradictions, string now, CancellationToken token) =>
        AcceptSnapshotAsync(HatvpConnector.Source, runId, snapshot.Document, unchanged, now,
            snapshot.ExportLastModified?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), positions,
            new Dictionary<string, object?>
            {
                ["received"] = snapshot.Received,
                ["valid"] = snapshot.Declarations.Count,
                ["rejected"] = snapshot.Rejected,
                ["excluded"] = snapshot.Excluded,
                ["unresolved"] = snapshot.Declarations.Count,
                ["duplicates"] = snapshot.Duplicates,
                ["contradictions"] = contradictions
            }, token, records: snapshot.Declarations.Count,
            exportLastModified: snapshot.ExportLastModified?.ToString("O", CultureInfo.InvariantCulture),
            collectionVersion: HatvpImport.MappingVersion);
}
