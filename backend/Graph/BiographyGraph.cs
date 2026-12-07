using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static readonly string[] BiographySources = [BiographyConnector.Source, EcologieBiographyConnector.Source];

    public async Task WriteBiographyAsync(string source, string runId, BiographyProfile profile, CancellationToken token)
    {
        var document = profile.Document;
        await WriteOwnedAsync(runId, document.Id,
            """
            WITH EXISTS {
                MATCH (tombstone:Withdrawal {id: $personId}) WHERE tombstone.purgedAt IS NOT NULL
            } AS purged
            MERGE (document:SourceDocument {id: $documentId})
            ON CREATE SET document += CASE WHEN purged THEN {} ELSE $properties END, document.connector = $source
            WITH document WHERE NOT purged
            SET document.updatedAt = $updatedAt
            WITH document
            MERGE (person:Person {id: $personId})
            ON CREATE SET person.name = $name, person.searchName = $name,
                person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
            MERGE (person)-[identity:SUPPORTED_BY]->(document)
            SET identity.name = $name
            WITH person, document
            UNWIND $rows AS row
            WITH person, document, row WHERE none(id IN [row.id, row.legacyId, row.previousId] WHERE EXISTS {
                MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
            })
            MERGE (organization:Organization {id: row.organizationId})
            MERGE (record:OrganizationRecord {id: organization.id + ':' + document.id})
            SET record.organizationId = organization.id, record.documentId = document.id,
                record.name = row.organization, record.searchName = row.organization, record.type = row.organizationType
            MERGE (organization)-[:DESCRIBED_BY]->(record)
            MERGE (record)-[recordProof:SUPPORTED_BY {positionId: row.id}]->(document)
            SET recordProof.locator = row.locator, recordProof.nature = 'institutional-biography'
            SET recordProof.attestedSiren = row.attestedSiren, recordProof.documentaryDesignations = row.documentaryDesignations
            FOREACH (reference IN row.organizationProofs |
                MERGE (evidence:SourceDocument {id: reference.id})
                ON CREATE SET evidence += reference.properties
                ON MATCH SET evidence.title = reference.properties.title
                MERGE (record)-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: row.id}]->(evidence)
                SET identifier.locator = reference.locator, identifier.nature = reference.nature,
                    identifier.recordUrl = reference.recordUrl, identifier.observedOrganizationOn = reference.observedOrganizationOn
            )
            MERGE (position:Position {id: row.id})
            ON CREATE SET position.status = 'documented', position.sector = row.sector, position.kind = row.kind,
                position.legacyId = row.legacyId, position.previousId = row.previousId
            MERGE (person)-[:HELD]->(position)
            MERGE (position)-[:AT {documentId: document.id}]->(organization)
            MERGE (position)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator, proof.nature = 'institutional-biography', proof.title = row.title,
                proof.startDate = row.startDate, proof.endDate = row.endDate, proof.sector = row.sector,
                proof.excerpt = row.excerpt
            """,
            new Dictionary<string, object?>
            {
                ["personId"] = $"biographies:person:{profile.Id}", ["name"] = $"{profile.GivenName} {profile.FamilyName}",
                ["properties"] = SourceDocumentProperties(document),
                ["updatedAt"] = profile.UpdatedAt,
                ["rows"] = profile.Positions.Select(position => new Dictionary<string, object?>
                {
                    ["id"] = $"biographies:position:{profile.Id}:{position.Id}",
                    ["legacyId"] = position.LegacyId is null ? null : $"biographies:position:{profile.Id}:{position.LegacyId}",
                    ["previousId"] = position.PreviousId is null ? null : $"biographies:position:{profile.Id}:{position.PreviousId}",
                    ["organizationId"] = $"biographies:org:{profile.Id}:{position.OrganizationId}",
                    ["organization"] = position.OrganizationName, ["organizationType"] = position.OrganizationType,
                    ["title"] = position.Title, ["sector"] = position.Sector, ["startDate"] = position.StartsAt,
                    ["endDate"] = position.EndsAt, ["locator"] = position.Locator,
                    ["excerpt"] = position.Excerpt, ["kind"] = position.Kind,
                    ["attestedSiren"] = position.OrganizationAttestation?.Siren,
                    ["documentaryDesignations"] = position.OrganizationAttestation?.DocumentaryDesignations,
                    ["organizationProofs"] = position.OrganizationAttestation?.Sources.Select(evidence =>
                        new Dictionary<string, object?>
                        {
                            ["id"] = evidence.Document.Id, ["properties"] = SourceDocumentProperties(evidence.Document),
                            ["locator"] = evidence.Locator, ["nature"] = evidence.Nature, ["recordUrl"] = evidence.RecordUrl,
                            ["observedOrganizationOn"] = evidence.ObservedOrganizationOn
                        }).ToArray() ?? [],
                }).ToArray()
            }, token, source, allowEmpty: true);
    }

    public async Task<bool> WouldLoseBiographyPositionsAsync(string source, string[] emptyProfiles, CancellationToken token)
    {
        if (emptyProfiles.Length == 0)
            return false;

        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState {id: $source})
            UNWIND $personIds AS personId
            MATCH (person:Person {id: personId})-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document:SourceDocument)
            MATCH (position)-[relation:AT]->(organization:Organization)
            WHERE document.id IN state.currentDocumentIds AND {{VisiblePosition}}
            RETURN personId LIMIT 1
            """, new { source, personIds = emptyProfiles.Select(id => $"biographies:person:{id}").ToArray() }, write: false, token);
        return rows.Count > 0;
    }

    public async Task WriteBiographyCollectionAsync(string source, string runId, SourceDocument collection,
        IReadOnlyList<BiographyProfile> profiles, CancellationToken token)
    {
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

    public Task AcceptBiographySnapshotAsync(string source, string runId, SourceDocument document, BiographyCollection collection,
        bool unchanged, string now, CancellationToken token) =>
        AcceptSnapshotAsync(source, runId, document, unchanged, now,
            null, collection.Profiles.Sum(profile => profile.Positions.Count), new Dictionary<string, object?>
            {
                ["received"] = collection.Received, ["valid"] = collection.Profiles.Count, ["rejected"] = 0,
                ["excluded"] = collection.Received - collection.Profiles.Count, ["unresolved"] = 0, ["duplicates"] = 0
            }, token, records: collection.Profiles.Count, collectionVersion: document.Sha256);
}
