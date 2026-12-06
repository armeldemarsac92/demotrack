using System.Diagnostics;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public Task AcceptDilaSnapshotAsync(string runId, DilaSnapshot snapshot, bool unchanged, string now,
        CancellationToken token) =>
        AcceptSnapshotAsync(DilaConnector.Source, runId, snapshot.Document, unchanged, now,
            snapshot.Document.PublishedAt, snapshot.Positions.Count, new Dictionary<string, object?>
            {
                ["received"] = snapshot.Received, ["rejected"] = snapshot.Rejected, ["duplicates"] = snapshot.Duplicates,
                ["valid"] = snapshot.Organizations.Count + snapshot.Positions.Count + snapshot.Hierarchy.Count,
                ["unresolved"] = snapshot.Positions.Count
            }, token, organizations: snapshot.Organizations.Count, hierarchyLinks: snapshot.Hierarchy.Count);

    private async Task AcceptSnapshotAsync(string source, string runId, SourceDocument sourceDocument, bool unchanged,
        string now, string? sourcePublishedAt, int positions, Dictionary<string, object?> counts,
        CancellationToken token, int? organizations = null, int? hierarchyLinks = null, int? records = null,
        string? exportLastModified = null)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: $source}), (document:SourceDocument {id: $documentId, connector: $source})
            WITH state, run, document, coalesce(state.acceptedSequence, 0) + 1 AS sequence,
                CASE WHEN state.acceptedSequence IS NULL THEN 'bootstrap' ELSE 'live' END AS mode,
                coalesce($sourcePublishedAt, state.latestObservedPublishedAt, state.acceptedPublishedAt,
                    state.publishedAt) AS latestObservedPublishedAt
            FOREACH (_ IN CASE WHEN $unchanged THEN [] ELSE [1] END |
                SET state.acceptedDocumentId = document.id, state.acceptedSequence = sequence,
                    state.acceptedPublishedAt = $sourcePublishedAt, state.lastAcceptedAt = $now,
                    state.acceptedOrganizations = $organizations, state.acceptedPositions = $positions,
                    state.acceptedHierarchyLinks = $hierarchyLinks, state.acceptedRecords = $records
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: $source, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: $observedAt, recordedAt: $now, sourcePublishedAt: $sourcePublishedAt,
                    idempotencyKey: $source + ':' + toString(sequence), partitionKey: $source, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode,
                    organizations: $organizations, positions: $positions, hierarchyLinks: $hierarchyLinks,
                    records: $records, exportLastModified: $exportLastModified
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
            )
            SET state.owner = null, state.leaseUntil = null,
                state.latestObservedPublishedAt = latestObservedPublishedAt,
                state.latestObservedExportLastModified = coalesce($exportLastModified,
                    state.latestObservedExportLastModified, state.acceptedExportLastModified, state.exportLastModified)
            SET run.finishedAt = $now, run.status = CASE WHEN $unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.publishedAt = $sourcePublishedAt
            SET run += $counts
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """,
            new
            {
                source, runId, eventId, documentId = sourceDocument.Id, now, unchanged, sourcePublishedAt,
                observedAt = sourceDocument.CollectedAt,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                counts, organizations, positions, hierarchyLinks, records, exportLastModified
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"La validation de la source {source} a perdu son verrou.");
        }
        activity?.SetTag("source", source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", sourceDocument.Id);
    }

    public async Task<string> ProjectSnapshotAsync(SourceSnapshotValidated snapshot, string now,
        CancellationToken token, bool rebuild = false)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: $source, eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {id: $documentId, connector: $source})
            WHERE event.sourceDocumentId = document.id AND event.aggregateSequence = $sequence
            MATCH (state:SourceState {id: $source}), (run:ImportRun {id: event.importRunId, source: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, run, state
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, document, run, state,
                CASE WHEN $rebuild AND state.acceptedSequence <> event.aggregateSequence THEN 'superseded'
                    WHEN $rebuild THEN 'rebuilt'
                    WHEN processed IS NOT NULL THEN 'duplicate'
                    WHEN coalesce(state.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                    // A more recent collection can already have removed a declaration or biography.
                    WHEN $source IN ['hatvp', 'biographies'] AND state.acceptedSequence > event.aggregateSequence THEN 'superseded'
                    ELSE 'projected' END AS outcome
            CALL (document, outcome) {
                WITH document, outcome
                WHERE $source = 'biographies' AND outcome IN ['projected', 'rebuilt']
                MATCH (document)-[:HAS_BIOGRAPHY_NOTICE]->(notice:SourceDocument {connector: 'biographies'})
                RETURN collect(notice) AS biographyNotices
            }
            WITH event, document, run, state, outcome, biographyNotices
            WHERE $source <> 'biographies' OR NOT outcome IN ['projected', 'rebuilt']
                OR size(biographyNotices) = event.records
            CALL (biographyNotices) {
                UNWIND biographyNotices AS notice
                MATCH (position:Position)-[proof:SUPPORTED_BY]->(notice)
                SET position.sector = proof.sector
                RETURN count(*) AS biographyPositions
            }
            FOREACH (_ IN CASE WHEN $source = 'biographies' AND outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentIds = [notice IN biographyNotices | notice.id]
                FOREACH (notice IN biographyNotices |
                    SET notice.imported = true
                    MERGE (run)-[:USED]->(notice))
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentId = document.id,
                    state.publishedAt = coalesce(event.sourcePublishedAt, document.publishedAt),
                    state.projectedSequence = event.aggregateSequence, state.lastSuccessfulAt = $now,
                    state.organizations = coalesce(event.organizations, state.organizations), state.positions = event.positions,
                    state.hierarchyLinks = coalesce(event.hierarchyLinks, state.hierarchyLinks),
                    state.records = coalesce(event.records, state.records),
                    state.exportLastModified = coalesce(event.exportLastModified, state.exportLastModified),
                    document.imported = true,
                    document.exportLastModified = coalesce(event.exportLastModified, document.exportLastModified),
                    run.status = 'succeeded', run.projectedAt = $now
            )
            FOREACH (_ IN CASE WHEN outcome = 'superseded' AND NOT $rebuild THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (processed:ProcessedMessage {id: event.id})
                ON CREATE SET processed.projection = $source, processed.processedAt = $now, processed.outcome = outcome
            )
            RETURN outcome
            """,
            new
            {
                eventId = snapshot.EventId.ToString("D"), source = snapshot.Source, documentId = snapshot.SourceDocumentId,
                sequence = snapshot.AggregateSequence, now, rebuild
            }, write: true, token);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException($"Le message de la source {snapshot.Source} ne correspond à aucun événement validé.");
    }

    public async Task<bool> RebuildSnapshotProjectionAsync(string source, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            MATCH (event:DomainEvent {source: state.id, aggregateSequence: state.acceptedSequence,
                eventType: 'SourceSnapshotValidated', schemaVersion: 1})
            RETURN event.id AS id, event.sourceDocumentId AS documentId, event.aggregateSequence AS sequence
            """, new { source }, write: false, token);
        var row = rows.SingleOrDefault();
        return row is not null && await ProjectSnapshotAsync(
            new SourceSnapshotValidated(Guid.ParseExact((string)row["id"], "D"), source,
                (string)row["documentId"], (long)row["sequence"]), now, token, rebuild: true) == "rebuilt";
    }
}
