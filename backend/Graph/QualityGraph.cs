namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<Dictionary<string, object?>> RecordGraphQualityAsync(string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            CALL () {
                {{CanonicalIdentityMatch}}
                RETURN collect(DISTINCT canonical.id) AS verifiedCanonicalIds
            }
            CALL (verifiedCanonicalIds) {
                MATCH (canonical:CanonicalPerson)-[:RESOLVED_FROM]->(:IdentityLink {active: true})
                WHERE NOT canonical.id IN verifiedCanonicalIds
                    AND NOT EXISTS { MATCH (:Withdrawal {id: canonical.id}) }
                RETURN count(DISTINCT canonical) AS activeIdentitiesWithoutCurrentProof
            }
            CALL () {
                MATCH (person:Person)
                WHERE person.identityCandidateDueAt IS NOT NULL
                RETURN count(person) AS pendingIdentityCandidatePeople, min(person.identityCandidateDueAt) AS oldestCandidate
            }
            WITH activeIdentitiesWithoutCurrentProof, pendingIdentityCandidatePeople, oldestCandidate, {
                organizationsWithConflictingLegalIdentities: COUNT {
                    MATCH (organization:Organization)-[identity:REGISTERED_AS]->(document:SourceDocument)
                    MATCH (legal:LegalIdentityState {siren: identity.siren, currentDocumentId: document.id})
                        -[:AUTHORIZES_LEGAL_DOCUMENT]->(document)
                    WHERE NOT coalesce(legal.diffusionRestricted, false)
                        AND NOT EXISTS { MATCH (:Withdrawal {id: organization.id}) }
                    WITH organization, count(DISTINCT legal.siren) AS sirens
                    WHERE sirens > 1
                    RETURN organization
                },
                positionsWithoutProof: COUNT {
                    MATCH (position:Position)
                    WHERE NOT EXISTS { MATCH (position)-[:SUPPORTED_BY]->(:SourceDocument) }
                },
                positionsWithoutActorOrEmployer: COUNT {
                    MATCH (position:Position)
                    WHERE NOT EXISTS { MATCH (:Person)-[:HELD]->(position) }
                        OR (NOT EXISTS { MATCH (position)-[:AT]->(:Organization) } AND NOT EXISTS {
                            MATCH (declarant:Person)-[:HELD]->(position)-[:DECLARED_IN]->(declaration:Declaration),
                                (declarant)-[:DECLARED]->(declaration)-[filing:SUPPORTED_BY]->
                                    (document:SourceDocument {connector: 'hatvp'}),
                                (position)-[proof:SUPPORTED_BY]->(document)
                            WHERE position.kind = 'elected_mandate' AND position.mandateGroupId IS NOT NULL
                                AND trim(filing.locator) <> '' AND proof.locator STARTS WITH filing.locator + '/'
                        })
                },
                decisionsWithoutProof: COUNT {
                    MATCH (decision:Decision)
                    WHERE NOT EXISTS { MATCH (decision)-[:SUPPORTED_BY]->(:SourceDocument) }
                },
                contradictoryDates: COUNT {
                    MATCH (position:Position)-[proof:SUPPORTED_BY]->(document:SourceDocument)
                    WHERE coalesce(proof.dateConflict, position.dateConflict, false) AND EXISTS {
                        MATCH (state:SourceState)
                        WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                    }
                    RETURN DISTINCT position
                },
                unresolvedIdentityGroups: COUNT {
                    MATCH (:IdentityCandidateGroup {status: 'unresolved'})
                },
                identityCandidateBootstrapPending: CASE WHEN EXISTS {
                    MATCH (:SourceSchedule {id: '{{IdentityCandidateSchedule}}', candidateBootstrapComplete: true})
                } THEN 0 ELSE 1 END,
                eventsWithoutOutbox: COUNT {
                    MATCH (event:DomainEvent)
                    WHERE NOT EXISTS { MATCH (:OutboxMessage {id: event.id}) }
                },
                confirmedWithoutProjection: COUNT {
                    MATCH (message:OutboxMessage {status: 'published'})
                    WHERE NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                },
                projectionsInProgress: COUNT {
                    MATCH (message:OutboxMessage)
                    WHERE message.projectionLeaseUntil > datetime.realtime()
                        AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                },
                failedProjections: COUNT {
                    MATCH (message:OutboxMessage)
                    WHERE message.projectionDeadLetteredAt IS NOT NULL
                        AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                },
                projectionsAwaitingDelivery: COUNT {
                    MATCH (message:OutboxMessage)
                    WHERE message.projectionRecoveryExhaustedAt IS NOT NULL
                        AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                },
                failedOutbox: COUNT { MATCH (:OutboxMessage {status: 'dead_letter'}) },
                expiredOutboxClaims: COUNT {
                    MATCH (message:OutboxMessage {status: 'publishing'})
                    WHERE message.availableAt <= datetime.realtime()
                },
                expiredImports: COUNT {
                    MATCH (state:SourceState) WHERE state.owner IS NOT NULL AND state.leaseUntil < datetime.realtime()
                },
                expiredScheduleClaims: COUNT {
                    MATCH (schedule:SourceSchedule)
                    WHERE schedule.claimId IS NOT NULL AND schedule.leaseUntil < datetime.realtime()
                },
                unresolvedVotesRetained: COUNT { MATCH (:UnresolvedVote) },
                physicallyPresentAfterPurge: COUNT {
                    MATCH (withdrawal:Withdrawal)
                    WHERE withdrawal.purgedAt IS NOT NULL AND (
                        EXISTS { MATCH (:Person {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Position {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Declaration {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:Decision {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:UnresolvedVote {personId: withdrawal.id}) } OR
                        EXISTS { MATCH (:Recusal {id: withdrawal.id}) } OR
                        EXISTS { MATCH (:EthicsOpinion {id: withdrawal.id}) })
                }
            } AS counts
            MERGE (report:GraphQuality {id: 'latest'})
            SET report += counts,
                report.activeIdentitiesWithoutCurrentProof = activeIdentitiesWithoutCurrentProof,
                report.pendingIdentityCandidatePeople = pendingIdentityCandidatePeople,
                report.identityCandidateBacklogAgeSeconds = coalesce(duration.inSeconds(oldestCandidate, datetime.realtime()).seconds, 0),
                report.checkedAt = $now
            RETURN report {.*, id: null} AS data
            """, new { now, id = (string?)null }, write: true, token);
        return new Dictionary<string, object?>((IDictionary<string, object?>)rows.Single()["data"]);
    }

    public Task<Dictionary<string, object?>?> ReadGraphQualityAsync(CancellationToken token) =>
        SingleMapAsync("MATCH (report:GraphQuality {id: 'latest'}) RETURN report {.*, id: null} AS data",
            null, token);
}
