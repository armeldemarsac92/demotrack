using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WriteParliamentaryMandatesAsync(
        string source, string runId, ParliamentaryMandates snapshot, CancellationToken token)
    {
        var document = snapshot.Document;
        var identitySource = source == AssembleeConnector.ArchiveSource ? AssembleeConnector.Source : source;
        await WriteDocumentAsync(source, runId, document, token);
        foreach (var actors in snapshot.Actors.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                WITH document, row, $identitySource + ':person:' + row.externalId AS personId
                WHERE NOT EXISTS { MATCH (tombstone:Withdrawal {id: personId}) WHERE tombstone.purgedAt IS NOT NULL }
                MERGE (person:Person {id: personId})
                ON CREATE SET person.name = row.name, person.searchName = row.name, person.resolutionStatus = 'source-scoped',
                    person.createdAt = document.collectedAt, person.externalId = row.externalId
                MERGE (person)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.name = row.name,
                    proof.declaredProfession = row.declaredProfession, proof.professionLocator = row.professionLocator
                """,
                new Dictionary<string, object?>
                {
                    ["identitySource"] = identitySource,
                    ["rows"] = actors.Select(actor => new Dictionary<string, object?>
                    {
                        ["externalId"] = actor.ExternalId, ["name"] = actor.Name,
                        ["locator"] = actor.Locator, ["declaredProfession"] = actor.DeclaredProfession,
                        ["professionLocator"] = actor.ProfessionLocator
                    }).ToArray()
                }, token, source, allowEmpty: true);
        }

        foreach (var bodies in snapshot.Bodies.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MERGE (organization:Organization {id: $identitySource + ':org:' + row.externalId})
                MERGE (record:OrganizationRecord {id: organization.id + ':' + document.id})
                SET record.organizationId = organization.id, record.documentId = document.id, record.name = row.name,
                    record.searchName = row.name, record.type = row.type, record.externalId = row.externalId
                MERGE (organization)-[:DESCRIBED_BY]->(record)
                MERGE (record)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.externalId = row.externalId, proof.nature = 'parliamentary-record'
                """,
                new Dictionary<string, object?>
                {
                    ["identitySource"] = identitySource,
                    ["rows"] = bodies.Select(body => new Dictionary<string, object?>
                    {
                        ["externalId"] = body.ExternalId, ["name"] = body.Name, ["type"] = body.Type,
                        ["locator"] = body.Locator
                    }).ToArray()
                }, token, source);
        }

        foreach (var mandates in snapshot.Mandates.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                MATCH (person:Person {id: $identitySource + ':person:' + row.actorId})
                MATCH (organization:Organization {id: $identitySource + ':org:' + row.bodyId})
                WITH document, row, person, organization,
                    $identitySource + ':position:' + row.externalId + ':' + row.bodyId AS legacyId
                WITH document, row, person, organization, legacyId, legacyId + ':' + row.actorId AS positionId
                WHERE none(id IN [positionId, legacyId] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                MERGE (position:Position:Mandate {id: positionId})
                ON CREATE SET position.sector = 'public', position.status = 'parliamentary-mandate',
                    position.externalId = row.externalId, position.legacyId = legacyId
                MERGE (person)-[:HELD]->(position)
                MERGE (position)-[:AT]->(organization)
                MERGE (position)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator, proof.externalId = row.externalId, proof.nature = 'parliamentary-record',
                    proof.title = row.title, proof.startDate = row.startDate, proof.endDate = row.endDate,
                    proof.publishedAt = row.publishedAt, proof.electedAt = row.electedAt, proof.sourceStatus = row.sourceStatus
                """,
                new Dictionary<string, object?>
                {
                    ["identitySource"] = identitySource,
                    ["rows"] = mandates.Select(mandate => new Dictionary<string, object?>
                    {
                        ["externalId"] = mandate.ExternalId, ["actorId"] = mandate.ActorId, ["bodyId"] = mandate.BodyId,
                        ["title"] = mandate.Title, ["startDate"] = DateText(mandate.StartsAt), ["endDate"] = DateText(mandate.EndsAt),
                        ["publishedAt"] = DateText(mandate.PublishedAt), ["electedAt"] = DateText(mandate.ElectedAt),
                        ["sourceStatus"] = mandate.SourceStatus, ["locator"] = mandate.Locator
                    }).ToArray()
                }, token, source, allowEmpty: true);
        }
    }

    public Task AcceptParliamentaryMandatesAsync(
        string source, string runId, ParliamentaryMandates snapshot, bool unchanged, string now, CancellationToken token) =>
        AcceptSnapshotAsync(source, runId, snapshot.Document, unchanged, now, snapshot.Document.PublishedAt, null,
            new Dictionary<string, object?>
            {
                ["received"] = snapshot.Received, ["valid"] = snapshot.Mandates.Count, ["rejected"] = snapshot.Rejected,
                ["excluded"] = snapshot.Excluded, ["unresolved"] = 0, ["duplicates"] = 0
            }, token, records: snapshot.Mandates.Count, exportLastModified: snapshot.ExportLastModified);

    private static string? DateText(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
