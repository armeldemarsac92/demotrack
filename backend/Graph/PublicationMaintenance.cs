namespace Demotrack.Graph;

internal sealed record PublicationPurgeResult(string Status, long DeletedNodes, long DeletedProofs);

internal sealed partial class GraphStore
{
    public async Task<PublicationPurgeResult> PurgeWithdrawnAsync(
        string id, string now, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("publication.purge");
        // Serialize deletion with the source writes managed by WriteOwnedAsync.
        var rows = await ExecuteAsync(
            """
            MATCH (withdrawal:Withdrawal {id: $id})
            CALL () {
                MATCH (state:SourceState)
                WITH state ORDER BY state.id
                SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
                RETURN count(*) AS lockedSources
            }
            OPTIONAL MATCH (person:Person {id: $id})
            OPTIONAL MATCH (position:Position {id: $id})
            OPTIONAL MATCH (declaration:Declaration {id: $id})
            OPTIONAL MATCH (decision:Decision {id: $id})
            WITH withdrawal, [node IN [person, position, declaration, decision]
                WHERE node IS NOT NULL AND NOT (node:Organization OR node:SourceDocument)] AS targets
            WITH withdrawal, CASE WHEN size(targets) = 1 THEN head(targets) END AS target
            WITH withdrawal, target, COLLECT {
                MATCH (target)-[link:HELD|DECLARED|SUBJECT_OF|HAS_CANDIDATE]->(fact)
                WHERE target:Person AND fact.id IS NOT NULL
                    AND NOT (fact:Organization OR fact:SourceDocument)
                    AND (split(fact.id, ':')[0] = split(target.id, ':')[0] AND (
                        type(link) = 'HELD' AND fact:Position OR
                        type(link) = 'DECLARED' AND fact:Declaration OR
                        type(link) = 'SUBJECT_OF' AND fact:Decision OR
                        type(link) = 'HAS_CANDIDATE' AND fact:BiographyTarget AND target.id STARTS WITH 'senat:person:'
                    ) OR type(link) = 'HAS_CANDIDATE' AND fact:WikidataCandidate
                        AND target.id STARTS WITH 'biographies:person:' AND fact.id STARTS WITH 'wikidata:')
                    AND NOT EXISTS {
                        MATCH (other:Person)-[:HELD|DECLARED|SUBJECT_OF|HAS_CANDIDATE]->(fact)
                        WHERE other <> target
                    }
                    AND NOT EXISTS {
                        MATCH (fact)-[:DECLARED_IN]->(declaration:Declaration)
                        WHERE NOT EXISTS { MATCH (target)-[:DECLARED]->(declaration) }
                            OR EXISTS { MATCH (other:Person)-[:DECLARED]->(declaration) WHERE other <> target }
                    }
                    AND NOT EXISTS {
                        MATCH (other:Person)-[:HELD]->(:Position)-[:DECLARED_IN]->(fact)
                        WHERE other <> target
                    }
                RETURN DISTINCT fact
            } AS personalFacts, COLLECT {
                MATCH (position:Position)-[:DECLARED_IN]->(target)
                WHERE target:Declaration AND position.id IS NOT NULL
                RETURN DISTINCT {position: position, exclusive:
                    NOT (position:Organization OR position:SourceDocument)
                        AND split(position.id, ':')[0] = split(target.id, ':')[0]
                        AND EXISTS { MATCH (:Person)-[:HELD]->(position) }
                        AND NOT EXISTS {
                            MATCH (position)-[:DECLARED_IN]->(other:Declaration) WHERE other <> target
                        }
                        AND NOT EXISTS {
                            MATCH (person:Person)-[:HELD]->(position)
                            WHERE NOT EXISTS { MATCH (person)-[:DECLARED]->(target) }
                        }}
            } AS declarationPositions, COLLECT {
                MATCH (review:IdentityCandidateGroup)-[:HAS_CANDIDATE]->(target)
                WHERE target:Person AND NOT EXISTS {
                    MATCH (review)-[:HAS_CANDIDATE]->(other:Person) WHERE other <> target
                }
                RETURN DISTINCT review
            } AS emptyReviews
            WITH CASE
                    WHEN target IS NOT NULL THEN 'purged'
                    WHEN withdrawal.purgedAt IS NOT NULL THEN 'already_purged'
                    ELSE 'unsupported_or_missing_target'
                END AS status,
                CASE WHEN target IS NULL THEN [] ELSE [target] + personalFacts
                    + [entry IN declarationPositions WHERE entry.exclusive | entry.position] END AS facts,
                [entry IN declarationPositions WHERE NOT entry.exclusive | entry.position.id] AS preservedPositionIds,
                emptyReviews
            CALL (facts) {
                UNWIND facts AS fact
                MATCH (event:DomainEvent {source: 'identity'})-[:OBSERVED_IDENTITY|USES_POSITION|USES_DECISION]->(fact)
                MATCH (link:IdentityLink {id: event.aggregateId})
                WITH DISTINCT link ORDER BY link.id
                SET link.lockVersion = coalesce(link.lockVersion, 0) + 1,
                    link.active = false, link.reconciliationDisabled = true
                REMOVE link.reviewKey, link.biographyId, link.senatorId, link.biographyCollectionVersion,
                    link.biographyDocumentId, link.senateDocumentId, link.biographyPositionId, link.firstMandateId,
                    link.lastMandateId, link.biographyLocator, link.senatorLocator, link.firstMandateLocator, link.lastMandateLocator,
                    link.dilaLocator, link.jorfLocator, link.officialReference
                WITH link
                CALL (link) {
                    MATCH (link)-[proof:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION]->()
                    DELETE proof
                }
                MATCH (event:DomainEvent {source: 'identity', aggregateId: link.id})
                SET event.privacyRedactedAt = coalesce(event.privacyRedactedAt, $now)
                REMOVE event.biographyId, event.senatorId, event.biographyCollectionVersion,
                    event.biographyDocumentId, event.senateDocumentId, event.biographyPositionId, event.firstMandateId,
                    event.lastMandateId, event.biographyLocator, event.senatorLocator, event.firstMandateLocator, event.lastMandateLocator,
                    event.dilaLocator, event.jorfLocator, event.officialReference
                WITH event
                CALL (event) {
                    MATCH (event)-[proof:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION]->()
                    DELETE proof
                }
            }
            CALL (facts) {
                UNWIND facts AS position
                MATCH (position:Position)-[:AT]->(:Organization)-[:DESCRIBED_BY]->(:OrganizationRecord)
                    -[proof:SUPPORTED_BY {positionId: position.id}]->(:SourceDocument)
                WITH DISTINCT proof
                DELETE proof
                RETURN count(*) AS deletedProofs
            }
            // These positions were hidden through their declaration and remain hidden after its deletion.
            FOREACH (positionId IN preservedPositionIds |
                MERGE (tombstone:Withdrawal {id: positionId})
                ON CREATE SET tombstone.createdAt = $now, tombstone.reason = 'withdrawn-declaration')
            FOREACH (fact IN facts |
                MERGE (tombstone:Withdrawal {id: fact.id})
                ON CREATE SET tombstone.createdAt = $now, tombstone.reason = 'privacy-purge'
                SET tombstone.purgedAt = coalesce(tombstone.purgedAt, $now)
                DETACH DELETE fact)
            FOREACH (review IN emptyReviews | DETACH DELETE review)
            WITH status, facts, emptyReviews, deletedProofs
            CALL () {
                MATCH (capture:InternalEvidenceCollection {source: 'wikidata', personId: $id})
                REMOVE capture.payload
            }
            RETURN status, size(facts) + size(emptyReviews) AS deletedNodes, deletedProofs
            """,
            new { id, now }, write: true, cancellationToken);

        if (rows.Count == 0)
        {
            return new PublicationPurgeResult("not_withdrawn", 0, 0);
        }

        var row = rows.Single();
        return new PublicationPurgeResult((string)row["status"], (long)row["deletedNodes"], (long)row["deletedProofs"]);
    }
}
