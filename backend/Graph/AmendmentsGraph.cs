using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    // Include the projection version so unchanged archives with unversioned authorship are imported again.
    private const string AmendmentAuthorshipVersion = "authorship-v2:";

    internal static string AmendmentCollectionVersion(string actorDocumentId) =>
        AmendmentAuthorshipVersion + actorDocumentId;

    public async Task WriteAmendmentsAsync(string source, string actorSource, string runId,
        SourceDocument document, string actorDocumentId, IReadOnlyList<ParliamentaryAmendment> amendments,
        CancellationToken token)
    {
        await WriteOwnedAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            MERGE (amendment:Amendment {id: row.id})
            SET amendment.externalId = row.externalId, amendment.stableId = row.stableId,
                amendment.textId = row.textId, amendment.number = row.number,
                amendment.date = row.date, amendment.status = row.status, amendment.url = row.url
            MERGE (amendment)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator
            WITH amendment, row
            CALL (amendment, row) {
                UNWIND row.signatories AS signatory
                MATCH (person:Person {id: $actorSource + ':person:' + signatory.actorId})
                    -[:SUPPORTED_BY]->(:SourceDocument {id: $actorDocumentId})
                MERGE (person)-[authorship:AUTHORED {role: signatory.role, actorDocumentId: $actorDocumentId}]->(amendment)
                SET authorship.locator = signatory.locator
            }
            """,
            new Dictionary<string, object?>
            {
                ["actorSource"] = actorSource,
                ["actorDocumentId"] = actorDocumentId,
                ["rows"] = amendments.Select(amendment =>
                {
                    var identity = actorSource == SenatConnector.Source
                        ? $"{amendment.TextId}:{amendment.Number}" : amendment.ExternalId;
                    var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{document.Id}\n{identity}")));
                    var stable = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                    return new Dictionary<string, object?>
                    {
                        ["id"] = $"{source}:{key}", ["externalId"] = amendment.ExternalId, ["textId"] = amendment.TextId,
                        ["stableId"] = $"{source}:amendment:{stable}",
                        ["number"] = amendment.Number, ["date"] = DateText(amendment.Date),
                        ["status"] = amendment.Status, ["url"] = amendment.Url, ["locator"] = amendment.Locator,
                        ["signatories"] = amendment.Signatories.Select(signatory => new Dictionary<string, object?>
                        {
                            ["actorId"] = signatory.ActorId, ["role"] = signatory.Role, ["locator"] = signatory.Locator
                        }).ToArray()
                    };
                }).ToArray()
            }, token, source);
    }

    public Task AcceptAmendmentsAsync(string source, string actorSource, string runId, SourceDocument document, string actorDocumentId,
        bool unchanged, string now, int amendments, int signatories, CancellationToken token) =>
        AcceptSnapshotAsync(source, runId, document, unchanged, now, document.PublishedAt, null,
            new Dictionary<string, object?>
            {
                ["received"] = amendments, ["valid"] = amendments, ["rejected"] = 0, ["duplicates"] = 0,
                ["signatories"] = signatories
            }, token, records: amendments, collectionVersion: AmendmentCollectionVersion(actorDocumentId),
            parliamentaryActors: (actorSource, actorDocumentId));

    public Task<Dictionary<string, object?>[]> AmendmentsAsync(string id, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            """
            MATCH (person:Person {id: $id})-[authorship:AUTHORED]->(amendment:Amendment)-[:SUPPORTED_BY]->(document)
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: amendment.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: amendment.stableId}) }
                AND (
                    state.collectionVersion = $authorshipVersion + authorship.actorDocumentId
                    OR (authorship.actorDocumentId IS NULL AND (
                        state.collectionVersion IS NULL OR (
                            NOT state.collectionVersion STARTS WITH $authorshipVersion AND EXISTS {
                                MATCH (person)-[:SUPPORTED_BY]->(:SourceDocument {id: state.collectionVersion})
                            }
                        )
                    ))
                )
            RETURN amendment { .id, .stableId, .externalId, .number, .textId, .status, .date, role: authorship.role, sources: [
                document {.*, externalId: amendment.externalId, recordUrl: amendment.url, locator: authorship.locator,
                    nature: 'parliamentary-record'}
            ] } AS data ORDER BY data.date DESC, data.id SKIP $skip LIMIT $limit
            """, new { id, skip, limit, authorshipVersion = AmendmentAuthorshipVersion }, token);
}
