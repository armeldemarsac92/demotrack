using System.Diagnostics;
using System.Globalization;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record JorfStockCoverage(
    string Selector, DateOnly CoverageStart, DateOnly CoverageEnd, string DocumentId, string Filename,
    string Sha256, DateOnly ArchiveDate, long ExtractionVersion);

internal sealed partial class GraphStore
{
    private static string JorfEvidence => JorfEvidenceFrom("document");

    private static string JorfEvidenceFrom(string document) => $$"""
        {{document}} {.*, archivePublishedAt: {{document}}.publishedAt, publishedAt: proof.publishedAt,
            externalId: text.id, title: proof.title, recordUrl: proof.url, locator: proof.locator, nature: 'official-act',
            locators: CASE WHEN proof.contextLocator IS NOT NULL THEN [proof.contextLocator, proof.locator] END,
            contextLocator: proof.contextLocator, contextExcerpt: proof.contextExcerpt}
        """;

    private const string JorfArchiveAccepted =
        "(coalesce(document.imported, false) OR EXISTS { " +
        "MATCH (:DomainEvent {source: 'jorf', eventType: 'SourceSnapshotValidated'})-[:BASED_ON]->(document) })";
    private const string JorfRecentCoverage =
        "(document.stockSelector = 'stock' OR document.id = 'jorf:' + document.sha256 OR " +
        "(document.coverageEnd = document.publishedAt AND " +
        "date(document.coverageStart) <= date(document.publishedAt) - duration('P30D')))";

    private static string JorfStockBoundary(string archive, string boundary, string legacyDate) =>
        $$"""
        coalesce(date({{archive}}.{{boundary}}),
            CASE WHEN {{archive}}.id = 'jorf:' + {{archive}}.sha256 THEN {{legacyDate}} END)
        """;

    private static string JorfCovers(string archive, string other) => $$"""
        (coalesce({{archive}}.archiveKey, {{archive}}.id) = coalesce({{other}}.archiveKey, {{other}}.id)
            OR ({{archive}}.filename STARTS WITH 'Freemium_jorf_global_'
                AND {{other}}.filename STARTS WITH 'Freemium_jorf_global_'
                AND {{JorfStockBoundary(archive, "coverageStart", $"date({archive}.publishedAt) - duration('P30D')")}}
                    <= {{JorfStockBoundary(other, "coverageStart", $"date({other}.publishedAt) - duration('P30D')")}}
                AND {{JorfStockBoundary(archive, "coverageEnd", $"date({archive}.publishedAt)")}}
                    >= {{JorfStockBoundary(other, "coverageEnd", $"date({other}.publishedAt)")}}))
        """;

    public async Task WriteJorfAsync(string runId, JorfSnapshot snapshot, CancellationToken cancellationToken)
    {
        const string source = "jorf";
        var document = snapshot.Document;
        await WriteDocumentAsync(source, runId, document, cancellationToken);

        var records = snapshot.Acts.SelectMany(act => act.Facts.Select(fact => new Dictionary<string, object?>
        {
            ["textId"] = act.JorfText, ["nor"] = act.Nor, ["title"] = act.Title,
            ["nature"] = act.Nature, ["url"] = act.Url, ["publishedAt"] = act.PublishedAt,
            ["signedAt"] = act.SignedAt, ["authority"] = act.Authority, ["ministry"] = act.Ministry,
            ["decisionId"] = $"jorf:decision:{fact.Id}", ["personId"] = $"jorf:person:{fact.Id}",
            ["kind"] = fact.Kind, ["personName"] = fact.PersonName, ["effectiveAt"] = fact.EffectiveAt,
            ["articleId"] = fact.ArticleId, ["locator"] = fact.Locator, ["excerpt"] = fact.Excerpt,
            ["contextLocator"] = fact.ContextLocator, ["contextExcerpt"] = fact.ContextExcerpt,
            ["governmentRole"] = fact.GovernmentRole
        }));
        foreach (var batch in records.Chunk(250))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                WITH document, row WHERE none(id IN [row.personId, row.decisionId] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                MERGE (text:LegalText {id: row.textId})
                MERGE (person:Person {id: row.personId})
                ON CREATE SET person.name = row.personName, person.searchName = row.personName,
                    person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
                MERGE (decision:Decision {id: row.decisionId})
                ON CREATE SET decision.kind = row.kind
                MERGE (person)-[:SUBJECT_OF]->(decision)
                MERGE (decision)-[:ESTABLISHED_BY]->(text)
                MERGE (text)-[:SUPPORTED_BY]->(document)
                MERGE (decision)-[proof:SUPPORTED_BY]->(document)
                SET proof.name = row.personName, proof.nor = row.nor, proof.title = row.title, proof.nature = row.nature, proof.url = row.url,
                    proof.publishedAt = row.publishedAt, proof.signedAt = row.signedAt, proof.authority = row.authority,
                    proof.ministry = row.ministry, proof.effectiveAt = row.effectiveAt, proof.articleId = row.articleId,
                    proof.locator = row.locator, proof.excerpt = row.excerpt,
                    proof.contextLocator = row.contextLocator, proof.contextExcerpt = row.contextExcerpt,
                    proof.governmentRole = row.governmentRole
                """, new Dictionary<string, object?> { ["rows"] = batch }, cancellationToken, source, allowEmpty: true);
        }
    }

    public async Task<bool> AcceptJorfArchiveAsync(
        string runId, JorfSnapshot snapshot, string now, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var factCount = snapshot.Acts.Sum(act => act.Facts.Count);
        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState {id: 'jorf'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: 'jorf'}),
                (document:SourceDocument {id: $documentId, connector: 'jorf'})
            WITH state, run, document, {{JorfArchiveAccepted}} AS unchanged,
                coalesce(state.acceptedSequence, 0) + 1 AS sequence,
                coalesce(state.acceptedPublishedAt, state.publishedAt) AS acceptedPublishedAt
            FOREACH (_ IN CASE WHEN unchanged THEN [] ELSE [1] END |
                SET state.acceptedSequence = sequence,
                    state.pendingProjections = coalesce(state.pendingProjections, 0) + 1,
                    document.archiveKey = $archiveKey, document.extractionVersion = $extractionVersion,
                    document.stockSelector = $stockSelector,
                    document.coverageStart = $coverageStart, document.coverageEnd = $coverageEnd
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: 'jorf', aggregateSequence: sequence,
                    source: 'jorf', sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: document.collectedAt, recordedAt: $now, sourcePublishedAt: document.publishedAt,
                    idempotencyKey: document.id, partitionKey: 'jorf', correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: toString($extractionVersion), reconciliationMode: 'additive',
                    records: $valid
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
            )
            SET state.owner = null, state.leaseUntil = null, state.lastAcceptedAt = $now,
                state.acceptedPublishedAt = CASE
                    WHEN acceptedPublishedAt IS NULL OR acceptedPublishedAt < document.publishedAt
                    THEN document.publishedAt ELSE acceptedPublishedAt END
            SET run.finishedAt = $now, run.status = CASE WHEN unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.publishedAt = document.publishedAt,
                run.received = $received, run.valid = $valid, run.rejected = 0, run.unresolved = $valid,
                run.duplicates = 0
            MERGE (run)-[:USED]->(document)
            RETURN unchanged
            """,
            new
            {
                runId, eventId, documentId = snapshot.Document.Id, now,
                archiveKey = snapshot.ArchiveKey, extractionVersion = JorfConnector.ExtractionVersion,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                received = snapshot.Articles + snapshot.Texts, valid = factCount,
                stockSelector = snapshot.Stock?.Selector,
                coverageStart = snapshot.Stock?.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                coverageEnd = snapshot.Stock?.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }, write: true, cancellationToken);
        var unchanged = rows.SingleOrDefault()?["unchanged"] as bool?
            ?? throw new InvalidOperationException("La validation JORF a perdu son verrou.");
        activity?.SetTag("source", JorfConnector.Source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", snapshot.Document.Id);
        return unchanged;
    }

    public async Task<string> ProjectJorfArchiveAsync(
        SourceSnapshotValidated snapshot, string now, CancellationToken cancellationToken, bool rebuild = false, TimeSpan? timeout = null)
    {
        // Every archive contributes its own proofs, regardless of the order of delivery.
        var rows = await ExecuteAsync(
            $$"""
            MATCH (event:DomainEvent {id: $eventId, source: 'jorf', eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {id: $documentId, connector: 'jorf'})
            WHERE event.sourceDocumentId = document.id AND event.aggregateSequence = $sequence
            MATCH (state:SourceState {id: 'jorf'}), (run:ImportRun {id: event.importRunId, source: 'jorf'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, run, state
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            CALL (document) {
                MATCH (peer:SourceDocument {connector: 'jorf', sha256: document.sha256, imported: true})
                WHERE peer <> document
                WITH document, peer,
                    coalesce(peer.extractionVersion, 1) - coalesce(document.extractionVersion, 1) AS versionDifference,
                    {{JorfCovers("peer", "document")}} AS peerCovers,
                    {{JorfCovers("document", "peer")}} AS documentCovers
                RETURN collect(CASE WHEN documentCovers AND
                    (versionDifference < 0 OR (versionDifference = 0 AND NOT coalesce(peerCovers, false))) THEN peer END) AS replaced,
                    count(CASE WHEN peerCovers AND
                        (versionDifference > 0 OR (versionDifference = 0 AND NOT coalesce(documentCovers, false))) THEN 1 END) > 0 AS superseded
            }
            WITH event, document, run, state, processed IS NULL AS firstDelivery, replaced, superseded,
                NOT coalesce(document.imported, false) OR size(replaced) > 0 AS newEvidence,
                CASE WHEN event.migrationVersion IS NULL THEN $now ELSE run.finishedAt END AS successfulAt
            CALL (document, firstDelivery, newEvidence, replaced, superseded) {
                WITH document, firstDelivery, newEvidence, replaced, superseded
                WHERE NOT superseded AND ($rebuild OR (firstDelivery AND newEvidence))
                WITH [document.id] + [peer IN replaced | peer.id] AS documents
                {{QueueIdentityCandidateDocuments}}
            }
            FOREACH (_ IN CASE WHEN (firstDelivery OR $rebuild) AND NOT superseded THEN [1] ELSE [] END |
                SET state.identityEvidenceRevision = coalesce(state.identityEvidenceRevision, 0) +
                        CASE WHEN newEvidence THEN 1 ELSE 0 END,
                    document.imported = true,
                    run.status = 'succeeded', run.projectedAt = $now,
                    state.projectedSequence = CASE
                        WHEN coalesce(state.projectedSequence, 0) < event.aggregateSequence
                        THEN event.aggregateSequence ELSE state.projectedSequence END,
                    state.publishedAt = CASE
                        WHEN state.publishedAt IS NULL OR state.publishedAt < document.publishedAt
                        THEN document.publishedAt ELSE state.publishedAt END,
                    state.lastSuccessfulAt = CASE
                        WHEN state.lastSuccessfulAt IS NULL OR state.lastSuccessfulAt < successfulAt
                        THEN successfulAt ELSE state.lastSuccessfulAt END
            )
            FOREACH (peer IN CASE WHEN (firstDelivery OR $rebuild) AND NOT superseded THEN replaced ELSE [] END |
                SET peer.imported = false
            )
            FOREACH (_ IN CASE WHEN firstDelivery THEN [1] ELSE [] END |
                SET state.pendingProjections = CASE WHEN state.pendingProjections > 0
                    THEN state.pendingProjections - 1 ELSE 0 END,
                    run.status = CASE WHEN superseded THEN 'superseded' ELSE run.status END
                CREATE (:ProcessedMessage {id: event.id, projection: 'jorf', processedAt: $now,
                    outcome: CASE WHEN superseded THEN 'superseded' ELSE 'projected' END})
            )
            FOREACH (_ IN CASE WHEN (firstDelivery OR $rebuild) AND newEvidence AND NOT superseded THEN [1] ELSE [] END |
                MERGE (schedule:SourceSchedule {id: 'identity'})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
                    schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            RETURN CASE WHEN superseded THEN 'superseded' WHEN $rebuild THEN 'rebuilt'
                WHEN firstDelivery THEN 'projected' ELSE 'duplicate' END AS outcome
            """,
            new
            {
                eventId = snapshot.EventId.ToString("D"), documentId = snapshot.SourceDocumentId,
                sequence = snapshot.AggregateSequence, now, rebuild
            }, write: true, cancellationToken, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le message JORF ne correspond à aucune archive validée.");
    }

    public async Task<bool> IsAcceptedJorfArchiveAsync(string id, CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (document:SourceDocument {id: $id, connector: 'jorf'})
            WHERE {{JorfArchiveAccepted}}
            RETURN document.id
            """, new { id }, write: false, cancellationToken);
        return rows.Count > 0;
    }

    public async Task<bool> IsImportedDocumentAsync(string id, CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {id: $id, imported: true}) RETURN document.id
            """,
            new { id }, write: false, cancellationToken);
        return rows.Count > 0;
    }

    public async Task<bool> HasJorfStockAsync(CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (document:SourceDocument {connector: 'jorf'})
            WHERE document.filename STARTS WITH 'Freemium_jorf_global_'
                AND {{JorfRecentCoverage}}
                AND {{JorfArchiveAccepted}}
            RETURN document.id LIMIT 1
            """, null, write: false, cancellationToken);
        return rows.Count > 0;
    }

    public async Task<string[]> AcceptedJorfFilenamesAsync(CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (document:SourceDocument {connector: 'jorf'})
            WHERE {{JorfArchiveAccepted}} AND document.extractionVersion = $extractionVersion AND
                (document.filename STARTS WITH 'JORF_' OR
                    (document.filename STARTS WITH 'Freemium_jorf_global_' AND {{JorfRecentCoverage}}))
            RETURN DISTINCT document.filename AS filename
            """, new { extractionVersion = JorfConnector.ExtractionVersion }, write: false, cancellationToken);
        return rows.Select(row => (string)row["filename"]).ToArray();
    }

    public async Task<JorfStockCoverage[]> JorfStockCoverageAsync(CancellationToken cancellationToken, bool includeAccepted = false)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (document:SourceDocument {connector: 'jorf'})
            WHERE document.filename STARTS WITH 'Freemium_jorf_global_'
                AND document.sha256 IS NOT NULL AND document.publishedAt IS NOT NULL
                AND (document.imported = true OR ($includeAccepted AND {{JorfArchiveAccepted}}))
            WITH document, coalesce(document.stockSelector, CASE
                WHEN document.id = 'jorf:' + document.sha256 THEN 'stock'
                WHEN document.id STARTS WITH 'jorf:' + document.sha256 + ':year:'
                    THEN 'stock:' + split(document.id, ':')[3]
                END) AS selector
            WHERE selector IS NOT NULL
            ORDER BY document.publishedAt DESC, document.filename DESC, coalesce(document.extractionVersion, 1) DESC,
                document.collectedAt DESC, document.id DESC
            WITH selector, head(collect(document)) AS document
            RETURN selector, document.id AS documentId, document.filename AS filename, document.sha256 AS sha256,
                document.publishedAt AS archiveDate, document.coverageStart AS coverageStart,
                document.coverageEnd AS coverageEnd, coalesce(document.extractionVersion, 1) AS extractionVersion
            ORDER BY selector
            """, new { includeAccepted }, write: false, cancellationToken);

        return rows.Select(row =>
        {
            var selector = (string)row["selector"];
            var archiveDate = ReadJorfDate((string)row["archiveDate"]);
            var (start, end) = row["coverageStart"] is string startDate && row["coverageEnd"] is string endDate
                ? (ReadJorfDate(startDate), ReadJorfDate(endDate))
                : LegacyJorfCoverage(selector, archiveDate);
            return new JorfStockCoverage(selector, start, end, (string)row["documentId"],
                (string)row["filename"], (string)row["sha256"], archiveDate, (long)row["extractionVersion"]);
        }).ToArray();
    }

    private static DateOnly ReadJorfDate(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (DateOnly Start, DateOnly End) LegacyJorfCoverage(string selector, DateOnly archiveDate)
    {
        if (selector == "stock")
        {
            return (archiveDate.AddDays(-JorfConnector.RecentPublicationDays), archiveDate);
        }

        var year = int.Parse(selector.AsSpan(6), CultureInfo.InvariantCulture);
        return (new DateOnly(year, 1, 1), year == archiveDate.Year ? archiveDate : new DateOnly(year, 12, 31));
    }

    public Task<Dictionary<string, object?>?> JorfPersonAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync(
            $$"""
            MATCH (person:Person {id: $id})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
            WITH person, COLLECT {
                MATCH (person)-[:SUBJECT_OF]->(decision:Decision)-[:ESTABLISHED_BY]->(text:LegalText)
                MATCH (decision)-[proof:SUPPORTED_BY]->(document:SourceDocument {connector: 'jorf', imported: true})
                WHERE NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                WITH decision, proof, text, document ORDER BY document.publishedAt DESC, document.id
                WITH decision, collect(proof)[0] AS preferred, collect({{JorfEvidence}}) AS sources
                RETURN decision { .id, .kind, title: preferred.title, nor: preferred.nor,
                    publishedAt: preferred.publishedAt, signedAt: preferred.signedAt, effectiveAt: preferred.effectiveAt,
                    authority: preferred.authority, ministry: preferred.ministry, excerpt: preferred.excerpt,
                    contextExcerpt: preferred.contextExcerpt, governmentRole: preferred.governmentRole, sources: sources } AS item
                ORDER BY item.publishedAt DESC, item.id LIMIT 100
            } AS decisions
            WHERE size(decisions) > 0
            RETURN person { .id, .name, .resolutionStatus, kind: 'person', positions: [], decisions: decisions } AS data
            """, new { id }, cancellationToken);
}
