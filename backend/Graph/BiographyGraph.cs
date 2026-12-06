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

    public async Task CompleteBiographiesAsync(string runId, IReadOnlyList<BiographyProfile> profiles,
        string version, bool unchanged, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'biographies'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId})
            CALL (run) {
                UNWIND $documentIds AS documentId
                MATCH (document:SourceDocument {id: documentId})
                CALL (document) {
                    MATCH (position:Position)-[proof:SUPPORTED_BY]->(document)
                    SET position.sector = proof.sector
                }
                MERGE (run)-[:USED]->(document)
                SET document.imported = true
                RETURN collect(document.id) AS documents
            }
            WITH state, run, documents
            WHERE size(documents) = size($documentIds)
            SET state.currentDocumentIds = documents, state.collectionVersion = $version,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null,
                run.finishedAt = $now, run.status = $status, run.received = size(documents), run.valid = size(documents),
                run.rejected = 0, run.unresolved = 0, run.duplicates = 0
            RETURN run.id AS id
            """,
            new
            {
                runId, documentIds = profiles.Select(profile => profile.Document.Id).ToArray(),
                version, now, status = unchanged ? "unchanged" : "succeeded"
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication des notices a perdu son verrou.");
        }
    }
}
