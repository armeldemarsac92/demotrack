using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WriteBiographyAsync(string runId, BiographyProfile profile, CancellationToken token)
    {
        const string source = BiographyConnector.Source;
        var document = profile.Document;
        await WriteDocumentAsync(source, runId, document, token);
        await WriteOwnedAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            SET document.updatedAt = $updatedAt
            WITH document WHERE NOT EXISTS {
                MATCH (tombstone:Withdrawal {id: $personId}) WHERE tombstone.purgedAt IS NOT NULL
            }
            MERGE (person:Person {id: $personId})
            ON CREATE SET person.name = $name, person.searchName = $name,
                person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
            MERGE (person)-[identity:SUPPORTED_BY]->(document)
            SET identity.name = $name
            WITH person, document
            UNWIND $rows AS row
            WITH person, document, row WHERE NOT EXISTS {
                MATCH (tombstone:Withdrawal {id: row.id}) WHERE tombstone.purgedAt IS NOT NULL
            }
            MERGE (organization:Organization {id: row.organizationId})
            MERGE (record:OrganizationRecord {id: organization.id + ':' + document.id})
            SET record.organizationId = organization.id, record.documentId = document.id,
                record.name = row.organization, record.searchName = row.organization, record.type = row.organizationType
            MERGE (organization)-[:DESCRIBED_BY]->(record)
            MERGE (record)-[recordProof:SUPPORTED_BY {positionId: row.id}]->(document)
            SET recordProof.locator = row.locator, recordProof.nature = 'institutional-biography'
            MERGE (position:Position {id: row.id})
            ON CREATE SET position.status = 'documented', position.sector = row.sector
            MERGE (person)-[:HELD]->(position)
            MERGE (position)-[:AT {documentId: document.id}]->(organization)
            MERGE (position)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator, proof.nature = 'institutional-biography', proof.title = row.title,
                proof.startDate = row.startDate, proof.endDate = row.endDate, proof.sector = row.sector
            """,
            new Dictionary<string, object?>
            {
                ["personId"] = $"biographies:person:{profile.Id}", ["name"] = $"{profile.GivenName} {profile.FamilyName}",
                ["updatedAt"] = profile.UpdatedAt,
                ["rows"] = profile.Positions.Select(position => new Dictionary<string, object?>
                {
                    ["id"] = $"biographies:position:{profile.Id}:{position.Id}",
                    ["organizationId"] = $"biographies:org:{profile.Id}:{position.OrganizationId}",
                    ["organization"] = position.OrganizationName, ["organizationType"] = position.OrganizationType,
                    ["title"] = position.Title, ["sector"] = position.Sector, ["startDate"] = position.StartsAt,
                    ["endDate"] = position.EndsAt, ["locator"] = position.Locator
                }).ToArray()
            }, token, source, allowEmpty: true);
    }

    public async Task WriteBiographyCollectionAsync(string runId, SourceDocument collection,
        IReadOnlyList<BiographyProfile> profiles, CancellationToken token)
    {
        const string source = BiographyConnector.Source;
        await WriteDocumentAsync(source, runId, collection, token);
        if (profiles.Count == 0)
        {
            return;
        }

        await WriteOwnedAsync(runId, collection.Id,
            """
            MATCH (collection:SourceDocument {id: $documentId, connector: $source})
            MATCH (notice:SourceDocument {connector: $source})
            WHERE notice.id IN $noticeIds
            WITH collection, collect(notice) AS notices
            WHERE size(notices) = size($noticeIds)
            UNWIND notices AS notice
            MERGE (collection)-[:HAS_BIOGRAPHY_NOTICE]->(notice)
            """,
            new Dictionary<string, object?>
            {
                ["noticeIds"] = profiles.Select(profile => profile.Document.Id).ToArray()
            }, token, source);
    }

    public Task AcceptBiographySnapshotAsync(string runId, SourceDocument document, BiographyCollection collection,
        bool unchanged, string now, CancellationToken token) =>
        AcceptSnapshotAsync(BiographyConnector.Source, runId, document, unchanged, now,
            null, collection.Profiles.Sum(profile => profile.Positions.Count), new Dictionary<string, object?>
            {
                ["received"] = collection.Received, ["valid"] = collection.Profiles.Count, ["rejected"] = 0,
                ["excluded"] = collection.Received - collection.Profiles.Count, ["unresolved"] = 0, ["duplicates"] = 0
            }, token, records: collection.Profiles.Count, collectionVersion: document.Sha256);
}
