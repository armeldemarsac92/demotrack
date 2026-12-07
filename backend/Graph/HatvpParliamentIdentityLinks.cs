using System.Security.Cryptography;
using System.Text;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string HatvpParliamentRule = "hatvp-parliament-institutional-reference-1";

    public async Task InvalidateObsoleteHatvpParliamentLinksAsync(string now, CancellationToken token)
    {
        await ExecuteAsync(
            $$"""
            MATCH (state:SourceState)
            WHERE state.id IN [$proofSource, 'hatvp', 'assemblee', 'senat']
            WITH state ORDER BY state.id
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH collect(state.id) AS sources
            WHERE $proofSource IN sources AND 'hatvp' IN sources AND ('assemblee' IN sources OR 'senat' IN sources)
            CALL () {
                {{HatvpParliamentEvidenceMatch}}
                RETURN collect(DISTINCT {actorId: actor.id, declarantId: declarant.id}) AS corroborated
            }
            MATCH (recorded:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked', derivationRuleVersion: $rule})
                -[:OBSERVED_IDENTITY {role: 'actor'}]->(actor:Person)
            MATCH (recorded)-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant:Person)
            MATCH (link:IdentityLink {id: recorded.aggregateId})
            WHERE recorded.aggregateSequence = link.reviewSequence AND NOT {actorId: actor.id, declarantId: declarant.id} IN corroborated
            WITH DISTINCT link, recorded ORDER BY link.id
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH link, recorded WHERE recorded.aggregateSequence = link.reviewSequence
                AND NOT coalesce(link.reconciliationDisabled, false)
            SET link.reviewSequence = link.reviewSequence + 1
            REMOVE link.reviewKey
            WITH link, randomUUID() AS eventId
            CREATE (event:DomainEvent {
                id: eventId, eventType: 'PersonIdentityLinkRevoked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                canonicalId: link.canonicalId, source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'hatvp-parliament-evidence-changed-1',
                reconciliationMode: 'correction', observedAt: $now, recordedAt: $now, correlationId: eventId
            })
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            """, new { now, rule = HatvpParliamentRule, proofSource = HatvpParliamentProofSource }, write: true, token);
    }

    public async Task<bool> AcceptHatvpParliamentIdentityAsync(HatvpParliamentEvidence candidate, string now,
        CancellationToken token, bool restore = false)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.link");
        var linkId = IdentityLinkId(HatvpParliamentRule, candidate.ActorId, candidate.DeclarantId);
        var canonicalId = "canonical:person:" + candidate.ActorId;
        var reviewKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            candidate.ActorDocumentId, candidate.HatvpDocumentId, candidate.XmlDocumentId, candidate.ReferenceId))));
        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState)
            WHERE state.id IN [$proofSource, 'hatvp', $actorSource]
            WITH state ORDER BY state.id
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH count(state) AS locked WHERE locked = 3
            CALL () {
                MATCH (reference:HatvpParliamentReference {id: $evidence.referenceId})
                {{HatvpParliamentEvidenceMatch}}
                WITH reference, index, xml, actor, actorDocument, declarant, declaration, hatvpDocument, evidence
                WHERE evidence = $evidence
                RETURN DISTINCT reference, index, xml, actor, actorDocument, declarant, declaration, hatvpDocument, evidence
            }
            WITH reference, index, xml, actor, actorDocument, declarant, declaration, hatvpDocument, evidence
            WHERE NOT EXISTS {
                MATCH (prior:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked'})
                    -[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant)
                MATCH (other:IdentityLink {id: prior.aggregateId})
                WHERE other.canonicalId <> $canonicalId AND other.reviewSequence = prior.aggregateSequence
                    AND NOT coalesce(other.reconciliationDisabled, false)
            }
            {{LockCanonicalIdentityReview}}
            MERGE (link:IdentityLink {id: $linkId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH reference, index, xml, actor, actorDocument, declarant, declaration, hatvpDocument, evidence, link, review
            WHERE ($restore AND (review.reconciliationDisabled OR coalesce(link.reconciliationDisabled, false))) OR
                (NOT $restore AND NOT review.reconciliationDisabled AND NOT coalesce(link.reconciliationDisabled, false) AND
                    (link.reviewKey IS NULL OR link.reviewKey <> $reviewKey))
            SET link.reviewSequence = coalesce(link.reviewSequence, 0) + 1, link.reviewKey = $reviewKey,
                link.reconciliationDisabled = false, link.canonicalId = $canonicalId, review.reconciliationDisabled = false
            CREATE (event:DomainEvent {
                id: $eventId, eventType: 'PersonIdentityLinked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                canonicalId: link.canonicalId,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: $rule,
                reconciliationMode: CASE WHEN $restore THEN 'correction' WHEN link.reviewSequence = 1 THEN 'bootstrap' ELSE 'live' END,
                observedAt: $now, recordedAt: $now, correlationId: $eventId, hatvpReferenceId: reference.id
            })
            CREATE (event)-[:OBSERVED_IDENTITY {role: 'actor'}]->(actor),
                (event)-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant),
                (event)-[:BASED_ON {role: 'actor'}]->(actorDocument),
                (event)-[:BASED_ON {role: 'hatvp'}]->(hatvpDocument),
                (event)-[:BASED_ON {role: 'index'}]->(index),
                (event)-[:BASED_ON {role: 'xml'}]->(xml),
                (event)-[:USES_DECLARATION {role: 'hatvp-declaration'}]->(declaration)
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """,
            new
            {
                now, canonicalId, linkId, restore, rule = HatvpParliamentRule, eventId = Guid.NewGuid().ToString("D"),
                actorSource = candidate.ActorId.Split(':', 2)[0], proofSource = HatvpParliamentProofSource,
                reviewKey,
                evidence = new
                {
                    actorId = candidate.ActorId, actorDocumentId = candidate.ActorDocumentId, actorLocator = candidate.ActorLocator,
                    declarantId = candidate.DeclarantId, declarationId = candidate.DeclarationId, externalId = candidate.ExternalId,
                    version = candidate.Version, hatvpDocumentId = candidate.HatvpDocumentId,
                    declarationLocator = candidate.DeclarationLocator, indexDocumentId = candidate.IndexDocumentId,
                    indexLocator = candidate.IndexLocator, xmlDocumentId = candidate.XmlDocumentId,
                    referenceId = candidate.ReferenceId, dossierUrl = candidate.DossierUrl
                }
            }, write: true, token);
        return rows.Count == 1;
    }

    private static string HatvpParliamentIdentityMatch => $$"""
        MATCH (canonical)-[:RESOLVED_FROM]->
            (link:IdentityLink {active: true, derivationRuleVersion: '{{HatvpParliamentRule}}'})
        WHERE NOT coalesce(link.reconciliationDisabled, false) AND link.reviewSequence = link.projectedSequence
        MATCH (reference:HatvpParliamentReference {id: link.hatvpReferenceId})
        CALL (reference) {
            {{HatvpParliamentEvidenceMatch}}
            RETURN DISTINCT xml, actor, actorDocument, actorName, declarant, declaration, hatvpDocument, declarationProof
        }
        MATCH (link)-[:BASED_ON {role: 'index'}]->(index:SourceDocument)
            -[row:INDEXES_HATVP_DECLARATION]->(reference)
        WITH canonical, link, reference, index, xml, actor, actorDocument, actorName, declarant, declaration,
            hatvpDocument, declarationProof, row
        WHERE canonical.id = 'canonical:person:' + actor.id
            AND NOT coalesce(actorDocument.internalOnly, false) AND NOT coalesce(hatvpDocument.internalOnly, false)
            AND NOT EXISTS {
                MATCH (state:SourceState) WHERE state.id IN [actorDocument.connector, hatvpDocument.connector]
                    AND coalesce(state.internalOnly, false)
            }
            AND NOT EXISTS { MATCH (:Withdrawal {id: index.id}) }
            AND EXISTS {
                MATCH (link)-[:OBSERVED_IDENTITY {role: 'actor'}]->(actor),
                    (link)-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant),
                    (link)-[:USES_DECLARATION {role: 'hatvp-declaration'}]->(declaration),
                    (link)-[:BASED_ON {role: 'actor'}]->(actorDocument),
                    (link)-[:BASED_ON {role: 'hatvp'}]->(hatvpDocument),
                    (link)-[:BASED_ON {role: 'xml'}]->(xml)
            }
        """;
}
