using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string AssembleeCollaborationIdPrefix = AssembleeConnector.Source + ":collaboration:";
    private const string AgasCollaborationIdPrefix = SenatAgasConnector.Source + ":collaboration:";

    public async Task WriteParliamentaryCollaborationsAsync(string source, string runId, SourceDocument document,
        IReadOnlyList<ParliamentaryCollaboration> collaborations, CancellationToken token)
    {
        foreach (var batch in collaborations.Chunk(500))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                WITH document, row, $source + ':person:' + row.actorId AS deputyId,
                    $source + ':position:' + row.mandateId + ':' + row.bodyId AS legacyMandateId
                MATCH (deputy:Person {id: deputyId})-[:HELD]->
                    (mandate:Mandate {id: legacyMandateId + ':' + row.actorId})-[:SUPPORTED_BY]->(document)
                OPTIONAL MATCH (guard:ParliamentaryCollaborationGuard {id: deputyId})
                WITH document, row, deputy, mandate, deputyId, legacyMandateId, guard
                WHERE none(id IN [deputyId, mandate.id, legacyMandateId, row.id, row.withdrawalId, document.id] WHERE EXISTS {
                    MATCH (:Withdrawal {id: id})
                }) AND (guard IS NULL OR row.withdrawalId IN guard.approvedKeys)
                MERGE (observation:ParliamentaryCollaboration {id: row.id})
                SET observation.givenName = row.givenName, observation.familyName = row.familyName,
                    observation.startDate = row.startDate, observation.endDate = row.endDate,
                    observation.withdrawalId = row.withdrawalId
                MERGE (deputy)-[:HAS_COLLABORATION]->(observation)
                MERGE (observation)-[:DURING_MANDATE]->(mandate)
                MERGE (observation)-[proof:SUPPORTED_BY]->(document)
                SET proof.locator = row.locator
                """,
                new Dictionary<string, object?>
                {
                    ["rows"] = batch.Select(row => new Dictionary<string, object?>
                    {
                        ["id"] = $"{source}:collaboration:{CollaborationHash(document.Id, row.Locator)}",
                        // This key only scopes a withdrawal across versions of a deputy's list.
                        ["withdrawalId"] = $"{source}:collaboration-withdrawal:{CollaborationHash(row.ActorId,
                            NormalizeCollaboratorName(row.GivenName), NormalizeCollaboratorName(row.FamilyName))}",
                        ["actorId"] = row.ActorId, ["mandateId"] = row.MandateId, ["bodyId"] = row.BodyId,
                        ["givenName"] = row.GivenName, ["familyName"] = row.FamilyName,
                        ["startDate"] = DateText(row.StartsAt), ["endDate"] = DateText(row.EndsAt), ["locator"] = row.Locator
                    }).ToArray()
                }, token, source, allowEmpty: true);
        }
    }

    public Task<Dictionary<string, object?>[]> ParliamentaryCollaborationsAsync(string id, int skip, int limit,
        CancellationToken token) => ReadAssemblyCollaborationsAsync(id, null, skip, limit, token);

    public Task<Dictionary<string, object?>[]> SearchParliamentaryCollaborationsAsync(string query, int skip, int limit,
        CancellationToken token) => ReadAssemblyCollaborationsAsync(null, query, skip, limit, token);

    private Task<Dictionary<string, object?>[]> ReadAssemblyCollaborationsAsync(string? id, string? query, int skip, int limit,
        CancellationToken token) =>
        MapsAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE NOT coalesce(state.internalOnly, false)
            MATCH (document:SourceDocument {id: state.currentDocumentId, connector: $source, imported: true})
                <-[proof:SUPPORTED_BY]-(observation:ParliamentaryCollaboration)<-[:HAS_COLLABORATION]-(deputy:Person)
            MATCH (deputy)-[nameProof:SUPPORTED_BY]->(document)
            MATCH (deputy)-[:HELD]->(mandate:Mandate)<-[:DURING_MANDATE]-(observation)
            MATCH (mandate)-[:AT]->(chamber:Organization), (mandate)-[:SUPPORTED_BY]->(document)
            OPTIONAL MATCH (guard:ParliamentaryCollaborationGuard {id: deputy.id})
            WITH deputy, coalesce(nameProof.name, deputy.name) AS deputyName,
                observation, proof, document, mandate, chamber, guard
            WHERE ($id IS NULL OR deputy.id = $id)
                AND ($query IS NULL OR toLower(observation.givenName + ' ' + observation.familyName) CONTAINS $query
                    OR toLower(observation.familyName + ' ' + observation.givenName) CONTAINS $query
                    OR toLower(deputyName) CONTAINS $query)
                AND none(id IN [deputy.id, mandate.id, coalesce(mandate.legacyId, mandate.id), chamber.id, observation.id,
                observation.withdrawalId, document.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND (guard IS NULL OR observation.withdrawalId IN guard.approvedKeys)
            RETURN observation { .id, kind: 'parliamentary-collaboration', .givenName, .familyName,
                startDate: observation.startDate, endDate: observation.endDate, observedAt: document.collectedAt,
                deputyId: deputy.id, deputyName: deputyName, deputyExternalId: deputy.externalId, mandateId: mandate.id,
                mandateExternalId: mandate.externalId,
                sources: [document {.*, locator: proof.locator, nature: 'parliamentary-record'}]} AS data
            ORDER BY data.familyName, data.givenName, data.deputyName, data.id SKIP $skip LIMIT $limit
            """, new { id, query, skip, limit, source = AssembleeConnector.Source }, token);

    private async Task WithdrawCollaborationAsync(string source, string id, string reason, string now, CancellationToken token)
    {
        // The reference is the document the withdrawn row came from, even if a newer one has since been projected.
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state
            MATCH (deputy:Person)-[:HAS_COLLABORATION]->(observation:ParliamentaryCollaboration {id: $id})
                -[:SUPPORTED_BY]->(evidence:SourceDocument {connector: $source})
            WITH state, deputy, observation, evidence, head(COLLECT {
                MATCH (event:DomainEvent {source: $source})-[:BASED_ON]->(evidence)
                RETURN event.aggregateSequence AS sequence ORDER BY sequence LIMIT 1
            }) AS baselineSequence, COLLECT {
                MATCH (deputy)-[:HAS_COLLABORATION]->(previous:ParliamentaryCollaboration)-[:SUPPORTED_BY]->(evidence)
                RETURN DISTINCT previous.withdrawalId
            } AS approvedKeys
            WITH deputy, observation, approvedKeys, coalesce(baselineSequence, state.projectedSequence, 0) AS targetSequence
            MERGE (guard:ParliamentaryCollaborationGuard {id: deputy.id})
            ON CREATE SET guard.approvedKeys = approvedKeys, guard.baselineSequence = targetSequence
            SET guard.approvedKeys = [key IN guard.approvedKeys WHERE key IN approvedKeys AND key <> observation.withdrawalId],
                guard.baselineSequence = CASE WHEN targetSequence < guard.baselineSequence
                    THEN targetSequence ELSE guard.baselineSequence END
            MERGE (withdrawal:Withdrawal {id: observation.withdrawalId})
            ON CREATE SET withdrawal.createdAt = $now, withdrawal.reason = $reason
            SET withdrawal.collaborationDeputyId = deputy.id
            WITH deputy, guard, withdrawal
            CALL (deputy, guard) {
                WITH deputy, guard WHERE $source = $agasSource
                MATCH (deputy)-[:HAS_COLLABORATION]->(candidate:ParliamentaryCollaboration)
                    -[:SUPPORTED_BY]->(:SourceDocument {connector: $source})
                WHERE NOT candidate.withdrawalId IN guard.approvedKeys
                REMOVE candidate.displayName
            }
            RETURN withdrawal.id AS id
            """, new { id, reason, now, source, agasSource = SenatAgasConnector.Source }, write: true, token);

        if (rows.Count == 0)
        {
            throw new ArgumentException("Identifiant de collaboration inconnu.");
        }
    }

    private static string CollaborationHash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    private static string NormalizeCollaboratorName(string name) =>
        name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
}
