namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<Dictionary<string, object?>> RecordGraphQualityAsync(string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            WITH {
                positionsWithoutProof: COUNT {
                    MATCH (position:Position)
                    WHERE NOT EXISTS { MATCH (position)-[:SUPPORTED_BY]->(:SourceDocument) }
                },
                positionsWithoutActorOrEmployer: COUNT {
                    MATCH (position:Position)
                    WHERE NOT EXISTS { MATCH (:Person)-[:HELD]->(position) }
                        OR NOT EXISTS { MATCH (position)-[:AT]->(:Organization) }
                },
                decisionsWithoutProof: COUNT {
                    MATCH (decision:Decision)
                    WHERE NOT EXISTS { MATCH (decision)-[:SUPPORTED_BY]->(:SourceDocument) }
                },
                contradictoryDates: COUNT {
                    MATCH (position:Position {dateConflict: true})-[:SUPPORTED_BY]->(document:SourceDocument)
                    WHERE EXISTS {
                        MATCH (state:SourceState)
                        WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                    }
                    RETURN DISTINCT position
                },
                unresolvedIdentityGroups: COUNT {
                    MATCH (:IdentityCandidateGroup {status: 'unresolved', lastObservedAt: $now})
                },
                eventsWithoutOutbox: COUNT {
                    MATCH (event:DomainEvent)
                    WHERE NOT EXISTS { MATCH (:OutboxMessage {id: event.id}) }
                },
                confirmedWithoutProjection: COUNT {
                    MATCH (message:OutboxMessage {status: 'published'})
                    WHERE NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                },
                failedOutbox: COUNT { MATCH (:OutboxMessage {status: 'dead_letter'}) },
                expiredOutboxClaims: COUNT {
                    MATCH (message:OutboxMessage {status: 'publishing'})
                    WHERE message.availableAt <= datetime.realtime()
                },
                expiredImports: COUNT {
                    MATCH (state:SourceState) WHERE state.owner IS NOT NULL AND state.leaseUntil < datetime.realtime()
                },
                physicallyPresentAfterPurge: COUNT {
                    MATCH (withdrawal:Withdrawal)
                    WHERE withdrawal.purgedAt IS NOT NULL AND (
                        EXISTS { MATCH (:Person {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Position {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Declaration {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Decision {id: withdrawal.id}) })
                }
            } AS counts
            MERGE (report:GraphQuality {id: 'latest'})
            SET report += counts, report.checkedAt = $now
            RETURN report {.*, id: null} AS data
            """, new { now }, write: true, token);
        return new Dictionary<string, object?>((IDictionary<string, object?>)rows.Single()["data"]);
    }

    public Task<Dictionary<string, object?>?> ReadGraphQualityAsync(CancellationToken token) =>
        SingleMapAsync("MATCH (report:GraphQuality {id: 'latest'}) RETURN report {.*, id: null} AS data",
            null, token);
}
