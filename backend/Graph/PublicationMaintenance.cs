using Demotrack.Ingestion;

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
            $$$"""
            OPTIONAL MATCH (collaboration:ParliamentaryCollaboration {id: $id})
            MATCH (withdrawal:Withdrawal {id: coalesce(collaboration.withdrawalId, $id)})
            CALL () {
                MATCH (state:SourceState)
                WITH state ORDER BY state.id
                SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
                RETURN count(*) AS lockedSources
            }
            CALL () {
                MATCH (state:SourceState {id: '{{{HatvpParliamentProofSource}}}'})
                {{{NormalizeHatvpParliamentXml}}}
            }
            OPTIONAL MATCH (person:Person {id: $id})
            OPTIONAL MATCH (position:Position {id: $id})
            OPTIONAL MATCH (declaration:Declaration {id: $id})
            OPTIONAL MATCH (decision:Decision {id: $id})
            OPTIONAL MATCH (recusal:Recusal {id: $id})
            OPTIONAL MATCH (ethics:EthicsOpinion {id: $id})
            WITH withdrawal, [node IN [person, position, declaration, decision, recusal, ethics]
                WHERE node IS NOT NULL AND NOT (node:Organization OR node:SourceDocument)] AS targets
            WITH withdrawal, targets, CASE WHEN size(targets) = 1 THEN head(targets) END AS target
            WITH withdrawal, target, COLLECT {
                WITH targets, target
                WHERE $id STARTS WITH 'hatvp:position:' AND (size(targets) = 0 OR target:Position)
                MATCH (person:Person)-[:HELD]->(successor:Position)
                    -[:DECLARED_IN]->(declaration:Declaration)
                WHERE successor.id STARTS WITH 'hatvp:position:' AND successor.id <> $id
                    AND (successor.previousId = $id OR (successor.legacyId = $id AND successor.kind = 'public_mandate'))
                    AND NOT (successor:Organization OR successor:SourceDocument)
                    AND declaration.id STARTS WITH 'hatvp:declaration:'
                    AND EXISTS { MATCH (person)-[:DECLARED]->(declaration) }
                    AND NOT EXISTS {
                        MATCH (other:Person)-[:HELD]->(successor) WHERE other <> person
                    }
                    AND NOT EXISTS {
                        MATCH (successor)-[:DECLARED_IN]->(other:Declaration) WHERE other <> declaration
                    }
                    AND (target IS NULL OR EXISTS {
                        MATCH (person)-[:HELD]->(target)-[:DECLARED_IN]->(declaration)
                    })
                RETURN DISTINCT successor
                UNION
                WITH withdrawal
                MATCH (scope:Withdrawal {id: withdrawal.mandateGroupId}),
                    (person:Person)-[:HELD]->(successor:Position {mandateGroupId: scope.id, kind: 'elected_mandate'})
                        -[:DECLARED_IN]->(declaration:Declaration)
                WHERE successor.id <> $id AND NOT successor.id IN coalesce(scope.retainedMandateIds, [])
                    AND successor.id STARTS WITH 'hatvp:position:' AND declaration.id STARTS WITH 'hatvp:declaration:'
                    AND NOT (successor:Organization OR successor:SourceDocument)
                    AND EXISTS { MATCH (person)-[:DECLARED]->(declaration) }
                    AND NOT EXISTS { MATCH (other:Person)-[:HELD]->(successor) WHERE other <> person }
                    AND NOT EXISTS { MATCH (successor)-[:DECLARED_IN]->(other:Declaration) WHERE other <> declaration }
                RETURN DISTINCT successor
                UNION
                WITH targets, target, withdrawal
                WHERE $id STARTS WITH 'biographies:position:ecologie-' AND (size(targets) = 0 OR target:Position)
                MATCH (person:Person {id: 'biographies:person:' + split($id, ':')[2]})-[:HELD]->(successor:Position)
                WHERE successor.id STARTS WITH 'biographies:position:ecologie-' AND successor.id <> $id
                    AND NOT (successor:Organization OR successor:SourceDocument)
                    AND (
                        $id IN successor.biographyAliases OR successor.id IN target.biographyAliases
                        OR ($id IN successor.biographyWithdrawalKeys AND coalesce(withdrawal.biographyRoleWide, true))
                        OR EXISTS {
                            MATCH (person)-[:HELD]->(resolved:Position)
                            WHERE $id IN resolved.biographyAliases AND successor.id IN resolved.biographyAliases
                        }
                        OR (successor.previousId = $id AND NOT EXISTS {
                            MATCH (person)-[:HELD]->(resolved:Position)
                            WHERE resolved.biographyGroupId IS NOT NULL
                                AND (resolved.id = $id OR $id IN resolved.biographyAliases)
                        } AND (target IS NULL OR EXISTS {
                            MATCH (target)-[earlier:SUPPORTED_BY]->(:SourceDocument {connector: 'ecologie-biographies'})
                            MATCH (successor)-[later:SUPPORTED_BY]->(:SourceDocument {connector: 'ecologie-biographies'})
                            WHERE earlier.startDate = later.startDate OR earlier.endDate = later.endDate
                        }))
                    )
                RETURN DISTINCT successor
            } AS correctedPositions, COLLECT {
                MATCH (observation:ParliamentaryCollaboration {withdrawalId: withdrawal.id})
                RETURN observation
                UNION
                MATCH (guard:ParliamentaryCollaborationGuard {id: withdrawal.collaborationDeputyId})
                MATCH (:Person {id: guard.id})-[:HAS_COLLABORATION]->(observation:ParliamentaryCollaboration)
                    -[:SUPPORTED_BY]->(document:SourceDocument)
                WHERE NOT observation.withdrawalId IN guard.approvedKeys AND NOT EXISTS {
                    MATCH (event:DomainEvent {source: document.connector})-[:BASED_ON]->(document)
                    WHERE event.aggregateSequence < guard.baselineSequence
                    MATCH (receipt:ProcessedMessage {id: event.id})
                    WHERE receipt.outcome IN ['projected', 'rebuilt']
                }
                RETURN observation
                UNION
                WITH target
                MATCH (target)-[:HAS_COLLABORATION|DURING_MANDATE]-(observation:ParliamentaryCollaboration)
                RETURN observation
            } AS collaborations, COLLECT {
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
            } AS emptyReviews, COLLECT {
                MATCH (vote:UnresolvedVote {personId: $id}) RETURN vote
            } AS unresolvedVotes
            WITH withdrawal, CASE
                    WHEN target IS NOT NULL OR size(correctedPositions) > 0 OR size(unresolvedVotes) > 0
                        OR size(collaborations) > 0 THEN 'purged'
                    WHEN withdrawal.purgedAt IS NOT NULL THEN 'already_purged'
                    ELSE 'unsupported_or_missing_target'
                END AS status,
                collaborations + correctedPositions + CASE WHEN target IS NULL THEN [] ELSE [target] + personalFacts
                    + [entry IN declarationPositions WHERE entry.exclusive | entry.position] END AS facts,
                [entry IN declarationPositions WHERE NOT entry.exclusive | entry.position.id] AS preservedPositionIds,
                emptyReviews, unresolvedVotes
            FOREACH (_ IN CASE WHEN status = 'purged' THEN [1] ELSE [] END |
                SET withdrawal.purgedAt = coalesce(withdrawal.purgedAt, $now))
            WITH status, facts, preservedPositionIds, emptyReviews, unresolvedVotes
            CALL (unresolvedVotes) {
                UNWIND unresolvedVotes AS vote
                DETACH DELETE vote
                RETURN count(*) AS deletedUnresolvedVotes
            }
            CALL (facts) {
                UNWIND facts AS person
                MATCH (person:Person)-[:SUPPORTED_BY]->(notice:SourceDocument)
                WHERE notice.connector IN $biographySources AND NOT EXISTS {
                    MATCH (other:Person)-[:SUPPORTED_BY]->(notice) WHERE other <> person
                }
                REMOVE notice.title, notice.url, notice.filename, notice.externalId
            }
            CALL (facts) {
                UNWIND facts AS fact
                WITH fact, facts
                WHERE fact:Declaration AND fact.id STARTS WITH 'hatvp:declaration:'
                    AND fact.externalId IS NOT NULL AND fact.version IS NOT NULL
                    AND NOT EXISTS {
                        MATCH (other:Declaration {externalId: fact.externalId, version: fact.version})
                            -[:SUPPORTED_BY]->(export:SourceDocument {connector: 'hatvp', imported: true})
                        MATCH (:SourceState {id: 'hatvp', currentDocumentId: export.id})
                        WHERE NOT other IN facts
                            AND NOT EXISTS { MATCH (:Withdrawal {id: other.id}) }
                            AND EXISTS {
                                MATCH (declarant:Person)-[:DECLARED]->(other)
                                WHERE NOT declarant IN facts AND NOT EXISTS { MATCH (:Withdrawal {id: declarant.id}) }
                            }
                    }
                WITH DISTINCT fact.externalId AS externalId, fact.version AS version
                MERGE (tombstone:Withdrawal {id: '{{{HatvpParliamentTuplePrefix}}}' + externalId + ':' + version})
                ON CREATE SET tombstone.createdAt = $now, tombstone.reason = 'privacy-purge', tombstone.purgedAt = $now
                RETURN collect({externalId: externalId, version: version}) AS withdrawnTuples
            }
            CALL (facts, withdrawnTuples) {
                CALL (facts, withdrawnTuples) {
                    UNWIND facts AS actor
                    WITH actor WHERE actor:Person AND (actor.id STARTS WITH 'assemblee:person:' OR actor.id STARTS WITH 'senat:person:')
                    MATCH (reference:HatvpParliamentReference {actorId: actor.id})
                    RETURN reference
                    UNION
                    UNWIND withdrawnTuples AS tuple
                    MATCH (reference:HatvpParliamentReference {externalId: tuple.externalId, version: tuple.version})
                    RETURN reference
                    UNION
                    UNWIND facts AS fact
                    MATCH (event:DomainEvent {source: 'identity'})-[:OBSERVED_IDENTITY|USES_DECLARATION]->(fact)
                    MATCH (reference:HatvpParliamentReference {id: event.hatvpReferenceId})
                    RETURN reference
                }
                WITH DISTINCT reference
                SET reference = {id: reference.id, purgedAt: coalesce(reference.purgedAt, $now)}
                WITH reference
                MATCH (:SourceDocument)-[row:INDEXES_HATVP_DECLARATION]->(reference)
                DELETE row
                RETURN count(*) AS deletedHatvpProofs
            }
            CALL (facts) {
                UNWIND facts AS fact
                MATCH (event:DomainEvent {source: 'identity'})-[:OBSERVED_IDENTITY|USES_POSITION|USES_DECISION|USES_DECLARATION]->(fact)
                MATCH (link:IdentityLink {id: event.aggregateId})
                WITH DISTINCT link ORDER BY link.id
                SET link.lockVersion = coalesce(link.lockVersion, 0) + 1,
                    link.active = false, link.reconciliationDisabled = true
                REMOVE link.reviewKey, link.biographyId, link.senatorId, link.biographyCollectionVersion,
                    link.biographyDocumentId, link.senateDocumentId, link.biographyPositionId, link.firstMandateId,
                    link.lastMandateId, link.biographyLocator, link.senatorLocator, link.firstMandateLocator, link.lastMandateLocator,
                    link.dilaLocator, link.jorfLocator, link.officialReference, link.hatvpReferenceId
                WITH link
                CALL (link) {
                    MATCH (link)-[proof:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION|USES_DECLARATION]->()
                    DELETE proof
                }
                MATCH (event:DomainEvent {source: 'identity', aggregateId: link.id})
                SET event.privacyRedactedAt = coalesce(event.privacyRedactedAt, $now)
                REMOVE event.biographyId, event.senatorId, event.biographyCollectionVersion,
                    event.biographyDocumentId, event.senateDocumentId, event.biographyPositionId, event.firstMandateId,
                    event.lastMandateId, event.biographyLocator, event.senatorLocator, event.firstMandateLocator, event.lastMandateLocator,
                    event.dilaLocator, event.jorfLocator, event.officialReference, event.hatvpReferenceId
                WITH event
                CALL (event) {
                    MATCH (event)-[proof:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION|USES_DECLARATION]->()
                    DELETE proof
                }
            }
            CALL (facts) {
                UNWIND facts AS position
                MATCH (position:Position)-[:AT]->(:Organization)-[:DESCRIBED_BY]->(:OrganizationRecord)
                    -[proof:SUPPORTED_BY|IDENTIFIER_SUPPORTED_BY {positionId: position.id}]->(:SourceDocument)
                WITH DISTINCT proof
                DELETE proof
                RETURN count(*) AS deletedProofs
            }
            CALL (facts) {
                CALL (facts) {
                    UNWIND facts AS position
                    MATCH (check:SyncCheck)-[:CHECKS_MANDATE]->(position:Position)
                    RETURN check
                    UNION
                    UNWIND facts AS declaration
                    MATCH (check:SyncCheck)-[:CHECKS_MANDATE]->(:Position)-[:DECLARED_IN]->(declaration:Declaration)
                    RETURN check
                }
                WITH DISTINCT check WHERE check.source STARTS WITH '{{{HatvpBodaccSource}}}:'
                    OR check.source STARTS WITH '{{{HatvpMunicipalRegistryConnector.Source}}}:'
                DETACH DELETE check
                RETURN count(*) AS deletedMandateChecks
            }
            CALL (facts) {
                UNWIND facts AS position
                MATCH (person:Person)-[:HELD]->(position:Position)
                    -[proof:SUPPORTED_BY]->(notice:SourceDocument {connector: 'ecologie-biographies'})
                WITH person, position, min(notice.collectedAt) AS observedAt,
                    collect(DISTINCT coalesce(proof.startDate, '') + '|' + coalesce(proof.endDate, '')) AS periods
                MERGE (tombstone:Withdrawal {id: position.id})
                ON CREATE SET tombstone.createdAt = $now, tombstone.reason = 'privacy-purge'
                // Tombstones generated by a period-specific purge inherit the fact's individual scope.
                SET tombstone.biographyGroupId = coalesce(position.biographyGroupId, position.previousId, position.id),
                    tombstone.biographyStable = position.biographyGroupId IS NOT NULL,
                    tombstone.biographyObservedAt = observedAt, tombstone.biographyPeriods = coalesce(position.biographyPeriods, periods),
                    tombstone.biographyAliases = position.biographyAliases, tombstone.biographyLegacyId = position.legacyId,
                    tombstone.biographyWithdrawalKeys = position.biographyWithdrawalKeys,
                    tombstone.biographyRoleWide = CASE WHEN position.id <> $id THEN coalesce(tombstone.biographyRoleWide, false)
                        ELSE tombstone.biographyRoleWide END
                MERGE (person)-[:WITHDRAWN_BIOGRAPHY_POSITION]->(tombstone)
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
            WITH status, facts, emptyReviews, deletedUnresolvedVotes, deletedMandateChecks,
                deletedProofs + deletedHatvpProofs AS deletedProofs
            CALL () {
                MATCH (capture:InternalEvidenceCollection {source: 'wikidata', personId: $id})
                REMOVE capture.payload
            }
            RETURN status, size(facts) + size(emptyReviews) + deletedUnresolvedVotes + deletedMandateChecks AS deletedNodes, deletedProofs
            """,
            new { id, now, biographySources = BiographySources }, write: true, cancellationToken);

        if (rows.Count == 0)
        {
            return new PublicationPurgeResult("not_withdrawn", 0, 0);
        }

        var row = rows.Single();
        return new PublicationPurgeResult((string)row["status"], (long)row["deletedNodes"], (long)row["deletedProofs"]);
    }
}
