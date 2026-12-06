namespace Demotrack.Graph;

internal sealed record DilaJorfReviewBatch(string DilaDocumentId, long JorfRevision, bool DirectoryChanged, string[] JorfDocumentIds);

internal sealed partial class GraphStore
{
    private const string DilaJorfRule = "dila-jorf-appointment-1";

    private static string DilaJorfLinkEvidence => $$"""
        MATCH (person:Person)-[:HELD]->(position:Position)-[assignment:SUPPORTED_BY]->(document)
        CALL (position) {
            MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)
            RETURN relation, organization, record
        }
        MATCH (record)-[:SUPPORTED_BY]->(document)
        WHERE record.documentId = document.id
        MATCH (jorf:Person)-[:SUBJECT_OF]->(decision:Decision {kind: 'nomination'})-[:ESTABLISHED_BY]->(text:LegalText)
        MATCH (decision)-[proof:SUPPORTED_BY]->(archive:SourceDocument {connector: 'jorf', imported: true})
        WHERE {{VisiblePosition}} AND none(id IN [document.id, record.id, jorf.id, decision.id, text.id, proof.articleId, archive.id]
            WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    public async Task<DilaJorfReviewBatch?> ReadDilaJorfReviewBatchAsync(CancellationToken token, bool pendingOnly = true)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (directory:SourceState {id: 'dila'}), (gazette:SourceState {id: 'jorf'})
            MATCH (document:SourceDocument {id: directory.currentDocumentId, connector: 'dila', imported: true})
            MATCH (archive:SourceDocument {connector: 'jorf', imported: true})
            WHERE NOT $pendingOnly OR coalesce(archive.dilaIdentityReviewedDocumentId, '') <> document.id
            RETURN document.id AS dilaDocumentId, coalesce(gazette.identityEvidenceRevision, 0) AS jorfRevision,
                coalesce(directory.identityReviewedDocumentId, '') <> document.id AS directoryChanged,
                collect(archive.id) AS jorfDocumentIds
            """, new { pendingOnly }, write: false, token);
        var row = rows.SingleOrDefault();
        return row is null ? null : new DilaJorfReviewBatch((string)row["dilaDocumentId"], (long)row["jorfRevision"],
            (bool)row["directoryChanged"],
            ((IEnumerable<object>)row["jorfDocumentIds"]).Cast<string>().ToArray());
    }

    public async Task CompleteDilaJorfReviewAsync(DilaJorfReviewBatch batch, CancellationToken token) =>
        await ExecuteAsync(
            """
            MATCH (directory:SourceState {id: 'dila'}), (gazette:SourceState {id: 'jorf'})
            SET directory.lockVersion = coalesce(directory.lockVersion, 0) + 1,
                gazette.lockVersion = coalesce(gazette.lockVersion, 0) + 1
            WITH directory, gazette WHERE directory.currentDocumentId = $dilaDocumentId
                AND coalesce(gazette.identityEvidenceRevision, 0) = $jorfRevision
            SET directory.identityReviewedDocumentId = directory.currentDocumentId
            WITH directory
            UNWIND $jorfDocumentIds AS archiveId
            MATCH (archive:SourceDocument {id: archiveId, connector: 'jorf', imported: true})
            SET archive.dilaIdentityReviewedDocumentId = directory.currentDocumentId
            """, new
            {
                dilaDocumentId = batch.DilaDocumentId, jorfRevision = batch.JorfRevision, jorfDocumentIds = batch.JorfDocumentIds
            }, write: true, token);

    public async Task InvalidateDilaJorfIdentitiesAsync(DilaJorfReviewBatch batch, DilaJorfIdentityReview review,
        string now, CancellationToken token)
    {
        await ExecuteAsync(
            """
            MATCH (directory:SourceState {id: 'dila'}), (gazette:SourceState {id: 'jorf'})
            SET directory.lockVersion = coalesce(directory.lockVersion, 0) + 1,
                gazette.lockVersion = coalesce(gazette.lockVersion, 0) + 1
            WITH directory, gazette WHERE directory.currentDocumentId = $dilaDocumentId
                AND coalesce(gazette.identityEvidenceRevision, 0) = $jorfRevision
            MATCH (recorded:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked', derivationRuleVersion: $rule})
                -[:OBSERVED_IDENTITY {role: 'dila'}]->(person:Person)
            MATCH (link:IdentityLink {id: recorded.aggregateId})
            WHERE link.reviewSequence = recorded.aggregateSequence AND NOT link.id IN $confirmed
                AND (person.id IN $affectedPeople OR ($directoryChanged AND NOT EXISTS {
                    MATCH (recorded)-[:BASED_ON {role: 'dila'}]->(:SourceDocument {id: $dilaDocumentId})
                }))
            WITH DISTINCT link, recorded ORDER BY link.id
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH link, recorded WHERE link.reviewSequence = recorded.aggregateSequence
                AND NOT coalesce(link.reconciliationDisabled, false)
            SET link.reviewSequence = link.reviewSequence + 1
            REMOVE link.reviewKey
            WITH link, randomUUID() AS eventId
            CREATE (event:DomainEvent {
                id: eventId, eventType: 'PersonIdentityLinkRevoked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                canonicalId: link.canonicalId,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'appointment-evidence-changed-1',
                reconciliationMode: 'correction', observedAt: $now, recordedAt: $now, correlationId: eventId
            })
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            """, new
            {
                now, rule = DilaJorfRule, dilaDocumentId = batch.DilaDocumentId, jorfRevision = batch.JorfRevision,
                directoryChanged = batch.DirectoryChanged, affectedPeople = review.AffectedPeople,
                confirmed = review.Corroborated.Where(appointment => appointment.DilaDocumentId == batch.DilaDocumentId)
                    .Select(DilaJorfLinkId).ToArray()
            }, write: true, token);
    }

    private static string DilaJorfLinkId(DilaJorfIdentityCandidate candidate) =>
        IdentityLinkId(DilaJorfRule, candidate.DilaPersonId, candidate.JorfPersonId);

    public async Task<bool> AcceptDilaJorfIdentityAsync(DilaJorfIdentityCandidate candidate, DilaJorfReviewBatch batch, string now,
        CancellationToken token, bool restore = false)
    {
        if (candidate.DilaDocumentId != batch.DilaDocumentId)
        {
            return false;
        }

        using var activity = Telemetry.Activities.StartActivity("identity.link");
        var canonicalId = "canonical:person:" + candidate.DilaPersonId;
        var linkId = DilaJorfLinkId(candidate);
        var rows = await ExecuteAsync(
            $$"""
            MATCH (directory:SourceState {id: 'dila'}), (gazette:SourceState {id: 'jorf'})
            SET directory.lockVersion = coalesce(directory.lockVersion, 0) + 1,
                gazette.lockVersion = coalesce(gazette.lockVersion, 0) + 1
            WITH directory, gazette WHERE directory.currentDocumentId = $dilaDocumentId
                AND coalesce(gazette.identityEvidenceRevision, 0) = $jorfRevision
            MATCH (document:SourceDocument {id: directory.currentDocumentId, connector: 'dila', imported: true}),
                (person:Person {id: $dilaPersonId}), (position:Position {id: $dilaPositionId}),
                (organization:Organization {id: $dilaOrganizationId}), (jorf:Person {id: $jorfPersonId}),
                (decision:Decision {id: $jorfDecisionId}), (archive:SourceDocument {id: $jorfDocumentId}),
                (text:LegalText {id: $jorfTextId})
            CALL (document, person, position, organization, jorf, decision, archive, text) {
                {{DilaJorfLinkEvidence}}
                WITH assignment, position, person, record, document, jorf, proof
                WHERE assignment.locator = $dilaLocator AND $reference IN assignment.references
                    AND position.title = $dilaRole AND person.givenName + ' ' + person.familyName = $dilaName
                    AND record.name = $dilaOrganization AND document.publishedAt = $dilaEvidenceDate
                    AND jorf.name = $jorfName AND proof.locator = $jorfLocator AND proof.articleId = $jorfArticleId
                    AND proof.excerpt = $jorfExcerpt AND proof.effectiveAt = $jorfEffectiveDate
                    AND proof.publishedAt = $jorfPublicationDate
                RETURN DISTINCT true AS verified
            }
            WITH document, person, position, jorf, decision, archive, verified
            WHERE verified AND NOT EXISTS { MATCH (:Withdrawal {id: $canonicalId}) }
                AND NOT EXISTS {
                    MATCH (prior:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked'})
                        -[:OBSERVED_IDENTITY {role: 'jorf'}]->(jorf)
                    MATCH (other:IdentityLink {id: prior.aggregateId})
                    WHERE other.id <> $linkId AND other.reviewSequence = prior.aggregateSequence
                        AND NOT coalesce(other.reconciliationDisabled, false)
                }
            {{LockCanonicalIdentityReview}}
            WITH document, person, position, jorf, decision, archive, review
            WHERE $restore = review.reconciliationDisabled
            MERGE (link:IdentityLink {id: $linkId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH document, person, position, jorf, decision, archive, review, link
            WHERE $restore OR (NOT coalesce(link.reconciliationDisabled, false) AND
                (link.reviewKey IS NULL OR link.reviewKey <> $reviewKey))
            SET review.reconciliationDisabled = false,
                link.reviewSequence = coalesce(link.reviewSequence, 0) + 1,
                link.reviewKey = $reviewKey, link.reconciliationDisabled = false, link.canonicalId = $canonicalId
            CREATE (event:DomainEvent {
                id: $eventId, eventType: 'PersonIdentityLinked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                canonicalId: link.canonicalId,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: $rule,
                reconciliationMode: CASE WHEN $restore THEN 'correction' WHEN link.reviewSequence = 1 THEN 'bootstrap' ELSE 'live' END,
                observedAt: $now, recordedAt: $now, correlationId: $eventId,
                dilaLocator: $dilaLocator, jorfLocator: $jorfLocator, officialReference: $reference
            })
            CREATE (event)-[:OBSERVED_IDENTITY {role: 'dila'}]->(person),
                (event)-[:OBSERVED_IDENTITY {role: 'jorf'}]->(jorf),
                (event)-[:BASED_ON {role: 'dila'}]->(document),
                (event)-[:BASED_ON {role: 'jorf'}]->(archive),
                (event)-[:USES_POSITION {role: 'dila-assignment'}]->(position),
                (event)-[:USES_DECISION {role: 'jorf-appointment'}]->(decision)
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """,
            new
            {
                now, canonicalId, linkId, restore, rule = DilaJorfRule, jorfRevision = batch.JorfRevision,
                eventId = Guid.NewGuid().ToString("D"),
                reviewKey = candidate.DilaDocumentId + ":" + candidate.JorfDocumentId + ":" + candidate.OfficialReference,
                dilaDocumentId = candidate.DilaDocumentId, dilaPersonId = candidate.DilaPersonId,
                dilaPositionId = candidate.DilaPositionId, dilaOrganizationId = candidate.DilaOrganizationId,
                jorfDocumentId = candidate.JorfDocumentId, jorfPersonId = candidate.JorfPersonId,
                jorfDecisionId = candidate.JorfDecisionId, jorfTextId = candidate.JorfTextId,
                jorfArticleId = candidate.JorfArticleId, dilaLocator = candidate.DilaLocator, jorfLocator = candidate.JorfLocator,
                reference = candidate.OfficialReference, dilaRole = candidate.DilaRole, dilaName = candidate.DilaName,
                dilaOrganization = candidate.DilaOrganization, dilaEvidenceDate = candidate.DilaEvidenceDate,
                jorfName = candidate.JorfName, jorfExcerpt = candidate.JorfExcerpt,
                jorfEffectiveDate = candidate.JorfEffectiveDate, jorfPublicationDate = candidate.JorfPublicationDate
            }, write: true, token);
        return rows.Count == 1;
    }

    private static string DilaJorfIdentityMatch => $$"""
        MATCH (canonical:CanonicalPerson)-[:RESOLVED_FROM]->(link:IdentityLink {active: true, derivationRuleVersion: '{{DilaJorfRule}}'})
        WHERE NOT coalesce(link.reconciliationDisabled, false) AND link.reviewSequence = link.projectedSequence
            AND NOT EXISTS { MATCH (:Withdrawal {id: canonical.id}) }
        MATCH (link)-[:OBSERVED_IDENTITY {role: 'dila'}]->(person:Person),
            (link)-[:BASED_ON {role: 'dila'}]->(document:SourceDocument {connector: 'dila', imported: true}),
            (link)-[:USES_POSITION {role: 'dila-assignment'}]->(position:Position)
        MATCH (:SourceState {id: 'dila', currentDocumentId: document.id})
        WITH DISTINCT canonical, link, person, document, position
        MATCH (link)-[:OBSERVED_IDENTITY {role: 'jorf'}]->(jorf:Person),
            (link)-[:BASED_ON {role: 'jorf'}]->(archive:SourceDocument {connector: 'jorf', imported: true}),
            (link)-[:USES_DECISION {role: 'jorf-appointment'}]->(decision:Decision)
        CALL (person, position, document, jorf, decision, archive, link) {
            {{DilaJorfLinkEvidence}}
            WITH assignment, decision, proof, text, archive, link
            WHERE assignment.locator = link.dilaLocator AND link.officialReference IN assignment.references
                AND proof.locator = link.jorfLocator
            RETURN DISTINCT {decision: decision, proof: proof, evidence: {{JorfEvidenceFrom("archive")}}} AS act
        }
        """;
}
