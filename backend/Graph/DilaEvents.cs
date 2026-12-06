using System.Diagnostics;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task AcceptDilaSnapshotAsync(string runId, DilaSnapshot snapshot, bool unchanged, string now,
        CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'dila'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId, connector: 'dila'})
            WITH state, run, document, coalesce(state.acceptedSequence, 0) + 1 AS sequence,
                CASE WHEN state.acceptedDocumentId IS NULL THEN 'bootstrap' ELSE 'live' END AS mode
            FOREACH (_ IN CASE WHEN $unchanged THEN [] ELSE [1] END |
                SET state.acceptedDocumentId = document.id, state.acceptedSequence = sequence,
                    state.acceptedOrganizations = $organizations, state.acceptedPositions = $positions,
                    state.acceptedHierarchyLinks = $hierarchyLinks
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: 'dila', aggregateSequence: sequence,
                    source: 'dila', sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: $observedAt, recordedAt: $now, sourcePublishedAt: $sourcePublishedAt,
                    idempotencyKey: 'dila:' + toString(sequence), partitionKey: 'dila', correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode,
                    organizations: $organizations, positions: $positions, hierarchyLinks: $hierarchyLinks
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
            )
            SET state.owner = null, state.leaseUntil = null,
                state.acceptedPublishedAt = $sourcePublishedAt, state.lastAcceptedAt = $now
            SET run.finishedAt = $now, run.status = CASE WHEN $unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.publishedAt = $sourcePublishedAt, run.received = $received, run.valid = $valid,
                run.rejected = $rejected, run.unresolved = $positions, run.duplicates = $duplicates
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """,
            new
            {
                runId, eventId, documentId = snapshot.Document.Id, now, unchanged,
                observedAt = snapshot.Document.CollectedAt, sourcePublishedAt = snapshot.Document.PublishedAt,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                received = snapshot.Received, rejected = snapshot.Rejected, duplicates = snapshot.Duplicates,
                organizations = snapshot.Organizations.Count, positions = snapshot.Positions.Count,
                hierarchyLinks = snapshot.Hierarchy.Count,
                valid = snapshot.Organizations.Count + snapshot.Positions.Count + snapshot.Hierarchy.Count
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La validation DILA a perdu son verrou.");
        }
        activity?.SetTag("source", DilaConnector.Source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", snapshot.Document.Id);
    }

    public async Task<string> ProjectDilaSnapshotAsync(Guid eventId, string documentId, long sequence, string now,
        CancellationToken token, bool rebuild = false)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: 'dila', eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {id: $documentId})
            WHERE event.sourceDocumentId = document.id AND event.aggregateSequence = $sequence
            MATCH (state:SourceState {id: 'dila'}), (run:ImportRun {id: event.importRunId})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, run, state
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, document, run, state,
                CASE WHEN $rebuild AND state.acceptedSequence <> event.aggregateSequence THEN 'superseded'
                    WHEN $rebuild THEN 'rebuilt'
                    WHEN processed IS NOT NULL THEN 'duplicate'
                    WHEN coalesce(state.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                    ELSE 'projected' END AS outcome
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentId = document.id,
                    state.publishedAt = coalesce(event.sourcePublishedAt, document.publishedAt),
                    state.projectedSequence = event.aggregateSequence, state.lastSuccessfulAt = $now,
                    state.organizations = event.organizations, state.positions = event.positions,
                    state.hierarchyLinks = event.hierarchyLinks, document.imported = true,
                    run.status = 'succeeded', run.projectedAt = $now
            )
            FOREACH (_ IN CASE WHEN outcome = 'superseded' AND NOT $rebuild THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (processed:ProcessedMessage {id: event.id})
                ON CREATE SET processed.projection = 'dila', processed.processedAt = $now, processed.outcome = outcome
            )
            RETURN outcome
            """, new { eventId = eventId.ToString("D"), documentId, sequence, now, rebuild }, write: true, token);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le message DILA ne correspond à aucun événement validé.");
    }

    public async Task<bool> RebuildDilaProjectionAsync(string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'dila'})
            MATCH (event:DomainEvent {source: state.id, aggregateSequence: state.acceptedSequence})
            RETURN event.id AS id, event.sourceDocumentId AS documentId, event.aggregateSequence AS sequence
            """, null, write: false, token);
        var row = rows.SingleOrDefault();
        return row is not null && await ProjectDilaSnapshotAsync(Guid.ParseExact((string)row["id"], "D"),
            (string)row["documentId"], (long)row["sequence"], now, token, rebuild: true) == "rebuilt";
    }
}
