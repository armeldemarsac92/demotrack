using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Demotrack.Graph;

internal sealed record SenateIdentityEvidence(string CanonicalId, string BiographyId, string SenatorId,
    string BiographyCollectionVersion, string BiographyDocumentId, string SenateDocumentId,
    string BiographyPositionId, string FirstMandateId, string LastMandateId,
    string BiographyLocator, string SenatorLocator, string FirstMandateLocator, string LastMandateLocator);

internal sealed partial class GraphStore
{
    private static string IdentityLinkId(string rule, string anchorId, string sourceId) =>
        "identity:link:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{rule}\n{anchorId}\n{sourceId}")));

    // Keep the manual decision across link replacements and recover older revocations on first use.
    private static string LockCanonicalIdentityReview => LockCanonicalIdentityReviewFor("$canonicalId");

    private static string LockCanonicalIdentityReviewFor(string canonicalId) => $$"""
        MERGE (review:CanonicalIdentityReview {id: {{canonicalId}}})
        SET review.lockVersion = coalesce(review.lockVersion, 0) + 1
        SET review.reconciliationDisabled = coalesce(review.reconciliationDisabled, EXISTS {
            MATCH (revoked:IdentityLink {reconciliationDisabled: true})
            WHERE revoked.id = {{canonicalId}} OR revoked.canonicalId = {{canonicalId}}
            MATCH (:DomainEvent {idempotencyKey: revoked.id + ':' + toString(revoked.reviewSequence),
                derivationRuleVersion: 'manual-revocation-1'})
        })
        """;

    private static string SenateBiographyProof => $$"""
        MATCH (person:Person)-[:HELD]->(position:Position)-[role:SUPPORTED_BY]->(document)
        MATCH (position)-[relation:AT]->(organization:Organization)
            -[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
        WHERE record.name = 'Sénat' AND coalesce(role.sector, position.sector) = 'public'
            AND toLower(trim(role.title)) =~ "^(mandat de )?sénat(eur|rice)($|,.*| (de |du |des |d[’']).*)"
            AND role.startDate =~ '^[0-9]{4}(-[0-9]{2}){0,2}$' AND role.endDate =~ '^[0-9]{4}(-[0-9]{2}){0,2}$'
            AND NOT coalesce(role.dateConflict, false) AND NOT coalesce(position.dateConflict, false)
            AND trim(role.locator) <> '' AND {{VisiblePosition}}
        """;

    private static string SenateTermBounds => $$"""
        CALL (senator, export) {
            WITH senator AS person, export AS document
            MATCH (person)-[:HELD]->(position:Position:Mandate)-[proof:SUPPORTED_BY]->(document)
            WHERE proof.title IN ['Mandat de sénateur', 'Mandat de sénatrice']
            OPTIONAL MATCH (position)-[relation:AT]->(organization:Organization {id: 'senat:org:senat'})
            WITH position, collect(DISTINCT {
                startDate: proof.startDate, endDate: proof.endDate, locator: proof.locator,
                valid: coalesce({{VisiblePosition}} AND EXISTS {
                    MATCH (organization)-[:DESCRIBED_BY]->(:OrganizationRecord {documentId: document.id})
                } AND NOT coalesce(position.dateConflict, false) AND NOT coalesce(proof.dateConflict, false)
                    AND proof.startDate =~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
                    AND proof.endDate =~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
                    AND proof.startDate <= proof.endDate AND trim(proof.locator) <> '', false)
            }) AS observations
            WITH position, observations[0] AS observed, size(observations) = 1 AS consistent
            ORDER BY observed.startDate, position.id
            WITH collect({position: position, startDate: observed.startDate, endDate: observed.endDate,
                locator: observed.locator, valid: observed.valid AND consistent}) AS terms, max(observed.endDate) AS latestEnd
            WHERE size(terms) > 0 AND all(term IN terms WHERE term.valid)
            RETURN terms[0] AS firstTerm, head([term IN terms WHERE term.endDate = latestEnd]) AS lastTerm
        }
        """;

    private static string SenateIdentityCandidates => $$"""
        CALL (biographies, senate) {
            WITH biographies, senate WHERE biographies.collectionVersion IS NOT NULL
            UNWIND biographies.currentDocumentIds AS documentId
            MATCH (notice:SourceDocument {id: documentId, connector: 'biographies', imported: true})
                <-[biographyName:SUPPORTED_BY]-(biography:Person)
            CALL (biography, notice) {
                WITH biography AS person, notice AS document
                {{SenateBiographyProof}}
                RETURN DISTINCT position AS summary, role
            }
            MATCH (senator:Person)-[senatorName:SUPPORTED_BY]->(export:SourceDocument {
                id: senate.currentDocumentId, connector: 'senat', imported: true
            })
            WHERE toLower(trim(senatorName.name)) = toLower(trim(biographyName.name))
                AND trim(senatorName.locator) <> ''
            {{SenateTermBounds}}
            WITH biographies, biography, senator, notice, export, summary, role, senatorName, firstTerm, lastTerm
            WHERE firstTerm.startDate STARTS WITH role.startDate AND lastTerm.endDate STARTS WITH role.endDate
            WITH biography, senator, collect(DISTINCT {
                biographyCollectionVersion: biographies.collectionVersion, biographyId: biography.id, senatorId: senator.id,
                biographyDocumentId: notice.id, senateDocumentId: export.id,
                biographyPositionId: summary.id, firstMandateId: firstTerm.position.id, lastMandateId: lastTerm.position.id,
                biographyLocator: role.locator, senatorLocator: senatorName.locator,
                firstMandateLocator: firstTerm.locator, lastMandateLocator: lastTerm.locator
            }) AS proofs
            WITH collect({biography: biography, senator: senator, proofs: proofs}) AS pairs
            UNWIND pairs AS pair
            WITH pair, pairs
            WHERE size(pair.proofs) = 1 AND single(other IN pairs WHERE other.biography = pair.biography)
                AND single(other IN pairs WHERE other.senator = pair.senator)
            WITH 'canonical:person:' + pair.senator.id AS canonicalId, pair.proofs[0] AS evidence
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: canonicalId}) }
            RETURN canonicalId, evidence
        }
        """;

    public async Task<SenateIdentityEvidence[]> FindSenateIdentityEvidenceAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
            {{SenateIdentityCandidates}}
            RETURN canonicalId, evidence
            """, null, write: false, token);
        return rows.Select(row =>
        {
            var evidence = (IDictionary<string, object>)row["evidence"];
            return new SenateIdentityEvidence((string)row["canonicalId"], (string)evidence["biographyId"], (string)evidence["senatorId"],
                (string)evidence["biographyCollectionVersion"], (string)evidence["biographyDocumentId"], (string)evidence["senateDocumentId"],
                (string)evidence["biographyPositionId"], (string)evidence["firstMandateId"], (string)evidence["lastMandateId"],
                (string)evidence["biographyLocator"], (string)evidence["senatorLocator"],
                (string)evidence["firstMandateLocator"], (string)evidence["lastMandateLocator"]);
        }).ToArray();
    }

    public async Task<bool> AcceptSenateIdentityAsync(SenateIdentityEvidence evidence, string now, CancellationToken token,
        bool restore = false)
    {
        var eventId = Guid.NewGuid().ToString("D");
        var rows = await ExecuteAsync(
            $$"""
            MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
            SET biographies.lockVersion = coalesce(biographies.lockVersion, 0) + 1,
                senate.lockVersion = coalesce(senate.lockVersion, 0) + 1
            WITH biographies, senate
            WHERE biographies.collectionVersion = $evidence.biographyCollectionVersion
                AND $evidence.biographyDocumentId IN biographies.currentDocumentIds
                AND $evidence.senateDocumentId = senate.currentDocumentId
            {{SenateIdentityCandidates}}
            WITH canonicalId, evidence WHERE canonicalId = $canonicalId AND evidence = $evidence
            {{LockCanonicalIdentityReview}}
            WITH canonicalId, evidence, review
            OPTIONAL MATCH (prior:IdentityLink {id: canonicalId})
            WITH canonicalId, evidence, prior, review
            WHERE ($restore AND prior IS NOT NULL) OR (NOT $restore AND NOT review.reconciliationDisabled)
            MERGE (link:IdentityLink {id: canonicalId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH link, evidence, review WHERE ($restore AND link.reconciliationDisabled = true) OR
                (NOT $restore AND NOT coalesce(link.reconciliationDisabled, false) AND
                    (link.reviewKey IS NULL OR link.reviewKey <> $reviewKey))
            MATCH (biography:Person {id: evidence.biographyId}), (senator:Person {id: evidence.senatorId}),
                (notice:SourceDocument {id: evidence.biographyDocumentId}), (export:SourceDocument {id: evidence.senateDocumentId}),
                (summary:Position {id: evidence.biographyPositionId}), (first:Position {id: evidence.firstMandateId}),
                (last:Position {id: evidence.lastMandateId})
            SET review.reconciliationDisabled = false,
                link.reviewSequence = coalesce(link.reviewSequence, 0) + 1, link.reviewKey = $reviewKey,
                link.reconciliationDisabled = false
            CREATE (event:DomainEvent {
                id: $eventId, eventType: 'PersonIdentityLinked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'senate-biography-2',
                reconciliationMode: CASE WHEN $restore THEN 'correction' WHEN link.reviewSequence = 1 THEN 'bootstrap' ELSE 'live' END,
                observedAt: $now, recordedAt: $now, correlationId: $eventId
            })
            SET event += evidence
            CREATE (event)-[:OBSERVED_IDENTITY {role: 'biography'}]->(biography),
                (event)-[:OBSERVED_IDENTITY {role: 'senate'}]->(senator),
                (event)-[:BASED_ON {role: 'biography'}]->(notice),
                (event)-[:BASED_ON {role: 'senate'}]->(export),
                (event)-[:USES_POSITION {role: 'biography-summary'}]->(summary),
                (event)-[:USES_POSITION {role: 'first-mandate'}]->(first),
                (event)-[:USES_POSITION {role: 'last-mandate'}]->(last)
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """, new
            {
                eventId, now, restore, canonicalId = evidence.CanonicalId,
                reviewKey = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence))),
                evidence = new
                {
                    biographyId = evidence.BiographyId, senatorId = evidence.SenatorId,
                    biographyCollectionVersion = evidence.BiographyCollectionVersion,
                    biographyDocumentId = evidence.BiographyDocumentId, senateDocumentId = evidence.SenateDocumentId,
                    biographyPositionId = evidence.BiographyPositionId, firstMandateId = evidence.FirstMandateId,
                    lastMandateId = evidence.LastMandateId, biographyLocator = evidence.BiographyLocator,
                    senatorLocator = evidence.SenatorLocator, firstMandateLocator = evidence.FirstMandateLocator,
                    lastMandateLocator = evidence.LastMandateLocator
                }
            }, write: true, token);
        return rows.Count == 1;
    }

    public async Task<bool> RevokeCanonicalIdentityAsync(string canonicalId, string now, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.revoke");
        var rows = await ExecuteAsync(
            $$"""
            {{LockCanonicalIdentityReview}}
            WITH review
            MATCH (link:IdentityLink)
            WHERE link.id = $canonicalId OR link.canonicalId = $canonicalId
            WITH review, link ORDER BY link.id
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH review, link WHERE link.reviewSequence IS NOT NULL AND NOT coalesce(link.reconciliationDisabled, false)
            SET review.reconciliationDisabled = true,
                link.reconciliationDisabled = true, link.reviewSequence = link.reviewSequence + 1
            WITH link, randomUUID() AS eventId
            CREATE (event:DomainEvent {
                id: eventId, eventType: 'PersonIdentityLinkRevoked', schemaVersion: 1,
                aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                canonicalId: link.canonicalId,
                source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'manual-revocation-1',
                reconciliationMode: 'correction', observedAt: $now, recordedAt: $now, correlationId: eventId
            })
            CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            RETURN event.id AS id
            """, new { canonicalId, now }, write: true, token);
        return rows.Count > 0;
    }

    public async Task<string> ProjectCanonicalIdentityAsync(Guid eventId, string canonicalId, long sequence, string now,
        CancellationToken token, bool rebuild = false, TimeSpan? timeout = null)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: 'identity', schemaVersion: 1})
            WHERE coalesce(event.canonicalId, event.aggregateId) = $canonicalId AND event.aggregateSequence = $sequence
                AND event.eventType IN ['PersonIdentityLinked', 'PersonIdentityLinkRevoked']
            MATCH (link:IdentityLink {id: event.aggregateId})
            SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
            WITH event, link
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, link, CASE
                WHEN event.privacyRedactedAt IS NOT NULL THEN 'redacted'
                WHEN $rebuild AND link.reviewSequence = event.aggregateSequence THEN 'rebuilt'
                WHEN processed IS NOT NULL THEN 'duplicate'
                WHEN link.reviewSequence > event.aggregateSequence
                    OR coalesce(link.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                ELSE 'projected' END AS outcome
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET link.projectedSequence = event.aggregateSequence,
                    link.active = event.eventType = 'PersonIdentityLinked'
                        AND (event.biographyCollectionVersion IS NOT NULL OR event.derivationRuleVersion IN $referenceRules)
                        AND NOT coalesce(link.reconciliationDisabled, false),
                    link.derivationRuleVersion = event.derivationRuleVersion,
                    link.dilaLocator = event.dilaLocator, link.jorfLocator = event.jorfLocator, link.officialReference = event.officialReference,
                    link.hatvpReferenceId = event.hatvpReferenceId,
                    link.projectedAt = $now, link.biographyId = event.biographyId, link.senatorId = event.senatorId,
                    link.biographyCollectionVersion = event.biographyCollectionVersion,
                    link.biographyDocumentId = event.biographyDocumentId, link.senateDocumentId = event.senateDocumentId,
                    link.biographyPositionId = event.biographyPositionId, link.firstMandateId = event.firstMandateId,
                    link.lastMandateId = event.lastMandateId, link.biographyLocator = event.biographyLocator,
                    link.senatorLocator = event.senatorLocator, link.firstMandateLocator = event.firstMandateLocator,
                    link.lastMandateLocator = event.lastMandateLocator
            )
            WITH event, link, outcome
            CALL (link, outcome) {
                WITH link, outcome WHERE outcome IN ['projected', 'rebuilt']
                MATCH (link)-[previous:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION|USES_DECLARATION]->()
                DELETE previous
            }
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] AND link.active THEN [1] ELSE [] END |
                MERGE (canonical:CanonicalPerson {id: coalesce(link.canonicalId, link.id)})
                MERGE (canonical)-[:RESOLVED_FROM]->(link)
            )
            WITH event, link, outcome
            CALL (event, link, outcome) {
                WITH event, link, outcome WHERE outcome IN ['projected', 'rebuilt'] AND link.active
                MATCH (event)-[proof:OBSERVED_IDENTITY|BASED_ON|USES_POSITION|USES_DECISION|USES_DECLARATION]->(target)
                FOREACH (_ IN CASE WHEN type(proof) = 'OBSERVED_IDENTITY' THEN [1] ELSE [] END |
                    MERGE (link)-[:OBSERVED_IDENTITY {role: proof.role}]->(target))
                FOREACH (_ IN CASE WHEN type(proof) = 'BASED_ON' THEN [1] ELSE [] END |
                    MERGE (link)-[:BASED_ON {role: proof.role}]->(target))
                FOREACH (_ IN CASE WHEN type(proof) = 'USES_POSITION' THEN [1] ELSE [] END |
                    MERGE (link)-[:USES_POSITION {role: proof.role}]->(target))
                FOREACH (_ IN CASE WHEN type(proof) = 'USES_DECISION' THEN [1] ELSE [] END |
                    MERGE (link)-[:USES_DECISION {role: proof.role}]->(target))
                FOREACH (_ IN CASE WHEN type(proof) = 'USES_DECLARATION' THEN [1] ELSE [] END |
                    MERGE (link)-[:USES_DECLARATION {role: proof.role}]->(target))
            }
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (receipt:ProcessedMessage {id: event.id})
                ON CREATE SET receipt.projection = 'identity', receipt.processedAt = $now, receipt.outcome = outcome
            )
            RETURN outcome
            """, new
            {
                eventId = eventId.ToString("D"), canonicalId, sequence, now, rebuild,
                referenceRules = new[] { DilaJorfRule, HatvpParliamentRule, HatvpGovernmentRule }
            }, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le rapprochement n’a pas d’événement accepté.");
    }

    public async Task<bool> RebuildCanonicalIdentitiesAsync(string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (link:IdentityLink)
            MATCH (event:DomainEvent {source: 'identity', aggregateId: link.id, aggregateSequence: link.reviewSequence})
            WHERE event.privacyRedactedAt IS NULL
            RETURN event.id AS id, coalesce(event.canonicalId, link.id) AS canonicalId, event.aggregateSequence AS sequence
            """, null, write: false, token);
        var rebuilt = false;
        foreach (var row in rows)
        {
            var outcome = await ProjectCanonicalIdentityAsync(Guid.ParseExact((string)row["id"], "D"),
                (string)row["canonicalId"], (long)row["sequence"], now, token, rebuild: true);
            rebuilt |= outcome == "rebuilt";
        }
        return rebuilt;
    }

    private static string SenateIdentityMatch => $$"""
        MATCH (canonical:CanonicalPerson)-[:RESOLVED_FROM]->(link:IdentityLink {active: true})
        WHERE NOT coalesce(link.reconciliationDisabled, false) AND link.reviewSequence = link.projectedSequence
            AND NOT EXISTS { MATCH (:Withdrawal {id: canonical.id}) }
        MATCH (biographies:SourceState {id: 'biographies'}), (senate:SourceState {id: 'senat'})
        WHERE link.biographyCollectionVersion = biographies.collectionVersion
            AND link.biographyDocumentId IN biographies.currentDocumentIds AND link.senateDocumentId = senate.currentDocumentId
        WITH DISTINCT canonical, link
        MATCH (link)-[:OBSERVED_IDENTITY {role: 'biography'}]->(biography:Person {id: link.biographyId})
            -[biographyName:SUPPORTED_BY]->(notice:SourceDocument {id: link.biographyDocumentId, connector: 'biographies', imported: true})
        MATCH (link)-[:BASED_ON {role: 'biography'}]->(notice)
        WITH DISTINCT canonical, link, biography, notice, biographyName
        MATCH (link)-[:OBSERVED_IDENTITY {role: 'senate'}]->(senator:Person {id: link.senatorId})
            -[senatorName:SUPPORTED_BY]->(export:SourceDocument {id: link.senateDocumentId, connector: 'senat', imported: true})
        MATCH (link)-[:BASED_ON {role: 'senate'}]->(export)
        WHERE senatorName.locator = link.senatorLocator
            AND toLower(trim(senatorName.name)) = toLower(trim(biographyName.name))
        WITH DISTINCT canonical, link, biography, senator, notice, export, biographyName, senatorName
        MATCH (link)-[:USES_POSITION {role: 'biography-summary'}]->(summary:Position {id: link.biographyPositionId}),
            (link)-[:USES_POSITION {role: 'first-mandate'}]->(first:Position {id: link.firstMandateId}),
            (link)-[:USES_POSITION {role: 'last-mandate'}]->(last:Position {id: link.lastMandateId})
        CALL (biography, notice, summary, link) {
            WITH biography AS person, notice AS document, summary AS position, link
            {{SenateBiographyProof}}
            WITH role, link WHERE role.locator = link.biographyLocator
            RETURN DISTINCT role AS biographyProof
        }
        {{SenateTermBounds}}
        WITH canonical, link, biography, senator, notice, export, summary, biographyName, senatorName, biographyProof,
            first, last, firstTerm, lastTerm
        WHERE firstTerm.position = first AND lastTerm.position = last AND firstTerm.locator = link.firstMandateLocator
            AND lastTerm.locator = link.lastMandateLocator AND firstTerm.startDate STARTS WITH biographyProof.startDate
            AND lastTerm.endDate STARTS WITH biographyProof.endDate

        """;

    private static string CanonicalIdentityMatch => CanonicalTargets + "\n" + CanonicalIdentityForTargets;

    private const string CanonicalTargets = """
        CALL () {
            MATCH (target:CanonicalPerson {id: $id})
            WHERE $id IS NOT NULL
            RETURN target
            UNION
            MATCH (:Person {id: $id})<-[:OBSERVED_IDENTITY]-(:IdentityLink {active: true})
                <-[:RESOLVED_FROM]-(target:CanonicalPerson)
            WHERE $id IS NOT NULL
            RETURN DISTINCT target
            UNION
            MATCH (target:CanonicalPerson)
            WHERE $id IS NULL
            RETURN target
        }
        """;

    private static string CanonicalIdentityForTargets => $$"""
        CALL (target) {
            WITH target AS canonical
            {{SenateIdentityMatch}}
            RETURN canonical, senatorName.name AS name,
                [{person: biography, document: notice, name: biographyName.name},
                    {person: senator, document: export, name: senatorName.name}] AS observed,
                [summary.id] AS excluded,
                [
                    notice {.*, locator: biographyProof.locator, nature: 'institutional-biography'},
                    export {.*, locator: senatorName.locator, nature: 'parliamentary-record'},
                    export {.*, locator: firstTerm.locator, nature: 'parliamentary-record'},
                    export {.*, locator: lastTerm.locator, nature: 'parliamentary-record'}
                ] AS evidence, [] AS acts, [] AS governmentMandates
            UNION ALL
            WITH target AS canonical
            {{DilaJorfIdentityMatch}}
            RETURN canonical, person.name AS name,
                [{person: person, document: document, name: person.name},
                    {person: jorf, document: archive, name: jorf.name}] AS observed,
                [] AS excluded, [document {.*, locator: link.dilaLocator, nature: 'observed'}, act.evidence] AS evidence,
                [act] AS acts, [] AS governmentMandates
            UNION ALL
            WITH target AS canonical
            {{HatvpParliamentIdentityMatch}}
            RETURN canonical, actorName.name AS name,
                [{person: actor, document: actorDocument, name: actorName.name},
                    {person: declarant, document: hatvpDocument, name: declarant.name}] AS observed,
                [] AS excluded,
                [
                    actorDocument {.*, locator: actorName.locator, nature: 'parliamentary-record'},
                    index {.*, locator: row.locator, nature: 'institutional-identifier', publicReference: false},
                    xml {.id, .sha256, .producer, .dataset, .license, .collectedAt,
                        title: 'Déclaration individuelle HATVP', url: reference.dossierUrl, externalId: declaration.externalId,
                        locator: '/declaration/uuid et /declaration/declarationVersion', nature: 'declaration',
                        publicReference: false},
                    hatvpDocument {.id, .sha256, .producer, .dataset, .title, .license, .collectedAt, .publishedAt,
                        url: reference.dossierUrl, recordUrl: reference.dossierUrl,
                        externalId: declaration.externalId, version: declaration.version,
                        locator: declarationProof.locator, nature: 'declaration'}
                ] AS evidence, [] AS acts, [] AS governmentMandates
            UNION ALL
            WITH target AS canonical
            {{HatvpGovernmentIdentityMatch}}
            WITH *, CASE WHEN mandate.kind = 'professional' THEN
                [mandateProof.locator + '/description', mandateProof.locator + '/employeur',
                    mandateProof.locator + '/dateDebut']
                    + CASE WHEN mandate.endDate IS NOT NULL THEN [mandateProof.locator + '/dateFin'] ELSE [] END
                ELSE [declarationProof.publicTitleLocator, mandateProof.locator, declarationProof.locator + '/general/dateDebutMandat']
                    + CASE WHEN mandate.endDate IS NOT NULL THEN [declarationProof.locator + '/general/dateFinMandat'] ELSE [] END
                END AS mandateLocators
            WITH *, hatvp {.*, externalId: declaration.externalId, version: declaration.version, filedAt: declarationProof.filedAt,
                locator: CASE WHEN mandate.kind = 'professional' THEN head(mandateLocators) ELSE declarationProof.locator END,
                declaredStartDate: mandate.startDate, declaredEndDate: mandate.endDate,
                locators: mandateLocators, nature: 'declaration'} AS hatvpEvidence
            RETURN canonical, person.name AS name,
                [{person: person, document: directory, name: person.name},
                    {person: jorf, document: archive, name: jorf.name},
                    {person: declarant, document: hatvp, name: declarant.name}] AS observed,
                [] AS excluded,
                [directory {.*, locator: link.dilaLocator, nature: 'observed'}, act.evidence, hatvpEvidence] AS evidence,
                [act] AS acts,
                [{observedId: assignment.id, declaredId: mandate.id,
                    decisionId: act.decision.id, declaration: hatvpEvidence, appointment: act.evidence,
                    publicOffice: mandate.kind = 'professional'}] AS governmentMandates
        }
        WITH canonical, min(name) AS name,
            reduce(members = [], entry IN collect(observed) | members + entry) AS observations,
            reduce(ids = [], entry IN collect(excluded) | ids + entry) AS excludedPositions,
            reduce(sources = [], entry IN collect(evidence) | sources + entry) AS proofs,
            reduce(entries = [], entry IN collect(acts) | entries + entry) AS officialActs,
            reduce(mandates = [], entry IN collect(governmentMandates) | mandates + entry) AS corroboratedMandates
        WHERE $id IS NULL OR canonical.id = $id OR any(entry IN observations WHERE entry.person.id = $id)
        WITH canonical, name, excludedPositions, officialActs, corroboratedMandates,
            reduce(sources = [], proof IN proofs | CASE
                WHEN any(existing IN sources WHERE existing.id = proof.id AND existing.locator = proof.locator)
                THEN sources ELSE sources + [proof] END) AS evidence,
            reduce(members = [], entry IN observations | CASE
                WHEN any(existing IN members WHERE existing.person = entry.person AND existing.document = entry.document)
                THEN members ELSE members + [entry] END) AS members
        WITH canonical, name, excludedPositions, officialActs, corroboratedMandates, evidence, members,
            reduce(identities = [], entry IN members | CASE
                WHEN any(existing IN identities WHERE existing.id = entry.person.id)
                THEN identities ELSE identities + [{id: entry.person.id, name: entry.name, kind: 'person'}] END) AS identities

        """;

    private const string CanonicalIdentityFields = """
        .id, name: name, kind: 'person', biographyPositionId: head(excludedPositions),
        identities: identities, sources: evidence
        """;

    public Task<Dictionary<string, object?>?> ReadCanonicalIdentityAsync(string id, CancellationToken token) =>
        SingleMapAsync(CanonicalIdentityMatch + $$"""
            RETURN canonical { {{CanonicalIdentityFields}} } AS data
            """, new { id }, token);

    private Task<Dictionary<string, object?>?> ReadCanonicalPersonAsync(string id, CancellationToken token) =>
        SingleMapAsync(CanonicalIdentityMatch + $$"""
            CALL (officialActs) {
                UNWIND officialActs AS act
                WITH DISTINCT act.decision AS decision, act.proof AS proof, act.evidence AS actEvidence
                WITH decision, head(collect(proof)) AS proof, collect(DISTINCT actEvidence) AS sources
                WITH decision { .id, .kind, title: proof.title, nor: proof.nor, publishedAt: proof.publishedAt,
                    signedAt: proof.signedAt, effectiveAt: proof.effectiveAt, authority: proof.authority,
                    ministry: proof.ministry, excerpt: proof.excerpt, contextExcerpt: proof.contextExcerpt,
                    governmentRole: proof.governmentRole, sources: sources } AS item
                ORDER BY item.publishedAt DESC, item.id
                RETURN collect(item) AS decisions
            }
            CALL (members, excludedPositions, corroboratedMandates) {
                CALL (members, excludedPositions, corroboratedMandates) {
                    {{CanonicalCareer}}
                }
                WITH data {{PersonCareerOrder}}
                RETURN collect(data) AS positions
            }
            RETURN canonical { {{CanonicalIdentityFields}}, resolutionStatus: 'documented-identity',
                positions: positions, decisions: decisions, declaredProfessions: COLLECT {
                    UNWIND members AS member
                    WITH member.person AS person, member.document AS document WHERE document.connector = 'assemblee'
                    MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
                    WHERE {{HasDeclaredProfession}}
                    RETURN DISTINCT {{DeclaredProfession}} AS profession ORDER BY profession.label
                }
            } AS data
            """, new { id, skip = 0, limit = 100 }, token);
}
