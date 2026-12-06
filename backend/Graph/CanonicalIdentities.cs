namespace Demotrack.Graph;

internal sealed record SenateIdentityEvidence(string CanonicalId, string BiographyId, string SenatorId,
    string BiographyDocumentId, string SenateDocumentId, string BiographyPositionId, string FirstMandateId, string LastMandateId);

internal sealed partial class GraphStore
{
    public async Task<SenateIdentityEvidence[]> FindSenateIdentityEvidenceAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
            MATCH (biography:Person)-[biographyName:SUPPORTED_BY]->(document:SourceDocument {connector: 'biographies', imported: true})
            WHERE document.id IN biographies.currentDocumentIds
            MATCH (biography)-[:HELD]->(summary:Position)-[role:SUPPORTED_BY]->(document)
            MATCH (summary)-[affiliation:AT]->(chamber:Organization)-[:DESCRIBED_BY]->(chamberRecord:OrganizationRecord {documentId: document.id})
            WHERE chamberRecord.name = 'Sénat' AND (role.sector = 'public' OR summary.sector = 'public')
                AND toLower(role.title) STARTS WITH 'sénat'
                AND role.startDate =~ '^[0-9]{4}(-[0-9]{2}){0,2}$' AND role.endDate =~ '^[0-9]{4}(-[0-9]{2}){0,2}$'
                AND {{PositionOrganization("summary", "affiliation", "chamber")}}
                AND none(id IN [biography.id, summary.id, chamber.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            MATCH (senator:Person)-[senatorName:SUPPORTED_BY]->(senateDocument:SourceDocument {id: senate.currentDocumentId, imported: true})
            WHERE toLower(trim(senatorName.name)) = toLower(trim(biographyName.name))
                AND NOT EXISTS { MATCH (:Withdrawal {id: senator.id}) }
            MATCH (senator)-[:HELD]->(mandate:Mandate)-[proof:SUPPORTED_BY]->(senateDocument)
            MATCH (mandate)-[:AT]->(:Organization {id: 'senat:org:senat'})
            WHERE coalesce(proof.title, mandate.title) IN ['Mandat de sénateur', 'Mandat de sénatrice']
                AND NOT EXISTS { MATCH (:Withdrawal {id: mandate.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: mandate.legacyId}) }
            WITH biography, summary, senator, document, senateDocument, role, mandate,
                coalesce(proof.startDate, mandate.startDate) AS startDate, coalesce(proof.endDate, mandate.endDate) AS endDate
            WHERE startDate IS NOT NULL AND endDate IS NOT NULL
            WITH biography, summary, senator, document, senateDocument, role, mandate, startDate, endDate
            ORDER BY startDate, mandate.id
            WITH biography, summary, senator, document, senateDocument, role,
                collect({id: mandate.id, startDate: startDate, endDate: endDate}) AS terms, max(endDate) AS lastEnd
            WHERE left(terms[0].startDate, 4) = left(role.startDate, 4) AND left(lastEnd, 4) = left(role.endDate, 4)
            WITH biography, collect(DISTINCT {
                senatorId: senator.id, biographyDocumentId: document.id, senateDocumentId: senateDocument.id,
                biographyPositionId: summary.id, firstMandateId: terms[0].id,
                lastMandateId: head([term IN terms WHERE term.endDate = lastEnd | term.id])
            }) AS matches
            WHERE size(matches) = 1
            WITH matches[0].senatorId AS senatorId, collect({biographyId: biography.id, evidence: matches[0]}) AS observations
            WHERE size(observations) = 1
            RETURN 'canonical:person:' + senatorId AS canonicalId, observations[0].biographyId AS biographyId,
                senatorId, observations[0].evidence AS evidence
            """, null, write: false, token);
        return rows.Select(row =>
        {
            var evidence = (IDictionary<string, object>)row["evidence"];
            return new SenateIdentityEvidence((string)row["canonicalId"], (string)row["biographyId"], (string)row["senatorId"],
                (string)evidence["biographyDocumentId"], (string)evidence["senateDocumentId"],
                (string)evidence["biographyPositionId"], (string)evidence["firstMandateId"], (string)evidence["lastMandateId"]);
        }).ToArray();
    }

    public async Task<bool> AcceptSenateIdentityAsync(SenateIdentityEvidence evidence, string now, CancellationToken token,
        bool restore = false)
    {
        var eventId = Guid.NewGuid().ToString("D");
        var rows = await ExecuteAsync(
            """
            MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
            WHERE $biographyDocumentId IN biographies.currentDocumentIds AND $senateDocumentId = senate.currentDocumentId
            OPTIONAL MATCH (prior:IdentityLink {id: $canonicalId})
            WITH prior WHERE NOT $restore OR prior IS NOT NULL
            MERGE (link:IdentityLink {id: $canonicalId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH link WHERE ($restore AND link.reconciliationDisabled = true) OR
                (NOT $restore AND NOT coalesce(link.reconciliationDisabled, false) AND
                    (link.reviewKey IS NULL OR link.reviewKey <> $reviewKey))
            SET link.reviewSequence = coalesce(link.reviewSequence, 0) + 1, link.reviewKey = $reviewKey,
                link.reconciliationDisabled = false
            CREATE (event:DomainEvent {
                id: $eventId, eventType: 'PersonIdentityLinked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'senate-biography-1',
                reconciliationMode: CASE WHEN $restore THEN 'correction' WHEN link.reviewSequence = 1 THEN 'bootstrap' ELSE 'live' END,
                observedAt: $now, recordedAt: $now, correlationId: $eventId,
                biographyId: $biographyId, senatorId: $senatorId, biographyDocumentId: $biographyDocumentId,
                senateDocumentId: $senateDocumentId, biographyPositionId: $biographyPositionId,
                firstMandateId: $firstMandateId, lastMandateId: $lastMandateId
            })
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """, new
            {
                eventId, now, restore, canonicalId = evidence.CanonicalId, biographyId = evidence.BiographyId,
                senatorId = evidence.SenatorId, biographyDocumentId = evidence.BiographyDocumentId,
                senateDocumentId = evidence.SenateDocumentId, biographyPositionId = evidence.BiographyPositionId,
                firstMandateId = evidence.FirstMandateId, lastMandateId = evidence.LastMandateId,
                reviewKey = string.Join('|', evidence.BiographyId, evidence.SenatorId, evidence.BiographyDocumentId,
                    evidence.SenateDocumentId, evidence.BiographyPositionId, evidence.FirstMandateId, evidence.LastMandateId)
            }, write: true, token);
        return rows.Count == 1;
    }

    public async Task<bool> RevokeCanonicalIdentityAsync(string canonicalId, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (link:IdentityLink {id: $canonicalId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH link WHERE link.reviewSequence IS NOT NULL AND NOT coalesce(link.reconciliationDisabled, false)
            SET link.reconciliationDisabled = true, link.reviewSequence = link.reviewSequence + 1
            CREATE (event:DomainEvent {
                id: $eventId, eventType: 'PersonIdentityLinkRevoked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'manual-revocation-1',
                reconciliationMode: 'correction', observedAt: $now, recordedAt: $now, correlationId: $eventId
            })
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """, new { canonicalId, now, eventId = Guid.NewGuid().ToString("D") }, write: true, token);
        return rows.Count == 1;
    }

    public async Task<string> ProjectCanonicalIdentityAsync(Guid eventId, string canonicalId, long sequence, string now,
        CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: 'identity', schemaVersion: 1})
            WHERE event.aggregateId = $canonicalId AND event.aggregateSequence = $sequence
                AND event.eventType IN ['PersonIdentityLinked', 'PersonIdentityLinkRevoked']
            MATCH (link:IdentityLink {id: event.aggregateId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH event, link
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, link, CASE
                WHEN processed IS NOT NULL THEN 'duplicate'
                WHEN link.reviewSequence > event.aggregateSequence
                    OR coalesce(link.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                ELSE 'projected' END AS outcome
            FOREACH (_ IN CASE WHEN outcome = 'projected' THEN [1] ELSE [] END |
                SET link.projectedSequence = event.aggregateSequence,
                    link.active = event.eventType = 'PersonIdentityLinked',
                    link.projectedAt = $now, link.biographyId = event.biographyId, link.senatorId = event.senatorId,
                    link.biographyDocumentId = event.biographyDocumentId, link.senateDocumentId = event.senateDocumentId,
                    link.biographyPositionId = event.biographyPositionId, link.firstMandateId = event.firstMandateId,
                    link.lastMandateId = event.lastMandateId
            )
            FOREACH (_ IN CASE WHEN outcome = 'projected' AND link.active THEN [1] ELSE [] END |
                MERGE (canonical:CanonicalPerson {id: link.id})
                MERGE (canonical)-[:RESOLVED_FROM]->(link)
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' THEN [] ELSE [1] END |
                CREATE (:ProcessedMessage {id: event.id, projection: 'identity', processedAt: $now, outcome: outcome})
            )
            RETURN outcome
            """, new { eventId = eventId.ToString("D"), canonicalId, sequence, now }, write: true, token);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le rapprochement n’a pas d’événement accepté.");
    }

    public Task<Dictionary<string, object?>?> ReadCanonicalIdentityAsync(string id, CancellationToken token) =>
        SingleMapAsync(
            """
            MATCH (canonical:CanonicalPerson)-[:RESOLVED_FROM]->(link:IdentityLink {active: true})
            WHERE NOT coalesce(link.reconciliationDisabled, false) AND link.reviewSequence = link.projectedSequence
                AND ($id = canonical.id OR $id IN [link.biographyId, link.senatorId])
            MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
            WHERE link.biographyDocumentId IN biographies.currentDocumentIds AND link.senateDocumentId = senate.currentDocumentId
            MATCH (biography:Person {id: link.biographyId})-[biographyName:SUPPORTED_BY]->(notice:SourceDocument {id: link.biographyDocumentId})
            MATCH (senator:Person {id: link.senatorId})-[senatorName:SUPPORTED_BY]->(export:SourceDocument {id: link.senateDocumentId})
            MATCH (biography)-[:HELD]->(summary:Position {id: link.biographyPositionId})-[biographyProof:SUPPORTED_BY]->(notice)
            MATCH (senator)-[:HELD]->(first:Position {id: link.firstMandateId})-[firstProof:SUPPORTED_BY]->(export)
            MATCH (senator)-[:HELD]->(last:Position {id: link.lastMandateId})-[lastProof:SUPPORTED_BY]->(export)
            WHERE none(id IN [canonical.id, biography.id, senator.id, summary.id, first.id, last.id, first.legacyId, last.legacyId]
                WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            RETURN canonical {.id, name: senatorName.name, kind: 'person',
                biographyPositionId: summary.id,
                identities: [biography {.id, name: biographyName.name, kind: 'person'},
                    senator {.id, name: senatorName.name, kind: 'person'}],
                sources: [
                    notice {.*, locator: biographyProof.locator, nature: 'institutional-biography'},
                    export {.*, locator: firstProof.locator, nature: 'parliamentary-record'},
                    export {.*, locator: lastProof.locator, nature: 'parliamentary-record'}
                ] } AS data
            """, new { id }, token);

    private async Task<Dictionary<string, object?>?> ReadCanonicalPersonAsync(string id, CancellationToken token)
    {
        var identity = await ReadCanonicalIdentityAsync(id, token);
        if (identity is null) return null;

        identity["resolutionStatus"] = "documented-identity";
        identity["positions"] = await CareerForIdentitiesAsync(ObservedIdentityIds(identity),
            (string)identity["biographyPositionId"]!, 0, 100, token);
        return identity;
    }

    private static string[] ObservedIdentityIds(Dictionary<string, object?> identity) =>
        ((IEnumerable<object>)identity["identities"]!)
        .Cast<IDictionary<string, object?>>().Select(observed => (string)observed["id"]!).ToArray();
}
