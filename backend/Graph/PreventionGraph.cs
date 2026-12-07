using System.Diagnostics;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WritePreventionAsync(
        string source, string runId, IReadOnlyList<PreventionFact> facts, CancellationToken token)
    {
        var label = source == EthicsConnector.Source ? "EthicsOpinion" : "Recusal";
        foreach (var group in facts.GroupBy(fact => fact.Document.Id))
        {
            var document = group.First().Document;
            await WriteDocumentAsync(source, runId, document, token);
            foreach (var batch in group.Chunk(250))
            {
                await WriteOwnedAsync(runId, document.Id,
                    $$"""
                    MATCH (document:SourceDocument {id: $documentId})
                    UNWIND $rows AS row
                    WITH document, row WHERE NOT EXISTS {
                        MATCH (tombstone:Withdrawal {id: row.id}) WHERE tombstone.purgedAt IS NOT NULL
                    }
                    MERGE (fact:{{label}} {id: row.id})
                    MERGE (fact)-[proof:SUPPORTED_BY]->(document)
                    ON CREATE SET proof += row
                    """,
                    new Dictionary<string, object?>
                    {
                        ["rows"] = batch.Select(fact => new Dictionary<string, object?>
                        {
                            ["id"] = fact.Id, ["number"] = fact.Number, ["title"] = fact.Title,
                            ["date"] = fact.Date, ["locator"] = fact.Locator, ["referenceUrl"] = fact.ReferenceUrl,
                            ["outcome"] = fact.Outcome, ["scope"] = fact.Scope, ["transferTo"] = fact.TransferTo,
                            ["effectiveAt"] = fact.EffectiveAt, ["excerpt"] = fact.Excerpt
                        }).ToArray()
                    }, token, source, allowEmpty: true);
            }
        }
    }

    public async Task<bool> AcceptPreventionAsync(
        string source, string runId, string[] documentIds, string version, int count, int rejected, int duplicates, string now,
        CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: $source})
            UNWIND $documentIds AS documentId
            MATCH (document:SourceDocument {id: documentId, connector: $source})
            WITH state, run, collect(document) AS documents
            WHERE size(documents) = size($documentIds)
            WITH state, run, documents,
                coalesce(state.acceptedCollectionVersion = $version, false) AS unchanged,
                coalesce(state.acceptedSequence, 0) + 1 AS sequence,
                CASE WHEN state.acceptedSequence IS NULL THEN 'bootstrap' ELSE 'live' END AS mode
            FOREACH (_ IN CASE WHEN unchanged THEN [] ELSE [1] END |
                SET state.acceptedDocumentId = $anchor, state.acceptedCollectionVersion = $version,
                    state.acceptedSequence = sequence, state.acceptedRecords = $count, state.lastAcceptedAt = $now
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: $source, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: $anchor, importRunId: run.id,
                    observedAt: $now, recordedAt: $now, records: $count,
                    collectionVersion: $version, documentCount: size(documents),
                    idempotencyKey: $source + ':' + toString(sequence), partitionKey: $source, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                FOREACH (document IN documents | CREATE (event)-[:BASED_ON]->(document))
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
            )
            FOREACH (document IN documents | MERGE (run)-[:USED]->(document))
            SET state.owner = null, state.leaseUntil = null,
                run.finishedAt = $now, run.status = CASE WHEN unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.received = $count + $rejected + $duplicates, run.valid = $count,
                run.rejected = $rejected, run.unresolved = 0, run.duplicates = $duplicates
            RETURN unchanged
            """,
            new
            {
                source, runId, eventId, documentIds, anchor = documentIds[0], version, count, rejected, duplicates, now,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString
            }, write: true, token);
        var unchanged = rows.SingleOrDefault()?["unchanged"] as bool?
            ?? throw new InvalidOperationException($"La validation de la source {source} a perdu son verrou ou ses pièces.");
        activity?.SetTag("source", source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", documentIds[0]);
        return unchanged;
    }

    public async Task<string> ProjectPreventionAsync(SourceSnapshotValidated snapshot, string now, CancellationToken token,
        bool rebuild = false, TimeSpan? timeout = null)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: $source, eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(anchor:SourceDocument {id: $documentId, connector: $source})
            WHERE event.sourceDocumentId = anchor.id AND event.aggregateSequence = $sequence
            CALL (event) {
                MATCH (event)-[:BASED_ON]->(document:SourceDocument {connector: $source})
                WITH document ORDER BY document.id
                RETURN collect(document) AS documents
            }
            WITH event, documents WHERE size(documents) = event.documentCount
            MATCH (state:SourceState {id: $source}), (run:ImportRun {id: event.importRunId, source: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, documents, state, run
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, documents, state, run,
                CASE WHEN $rebuild AND state.acceptedSequence = event.aggregateSequence THEN 'rebuilt'
                    WHEN processed IS NOT NULL THEN 'duplicate'
                    WHEN coalesce(state.projectedSequence, 0) >= event.aggregateSequence
                        OR state.acceptedSequence > event.aggregateSequence THEN 'superseded'
                    ELSE 'projected' END AS outcome
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.publicReferenceIds = [document IN documents | document.id],
                    state.collectionVersion = event.collectionVersion, state.records = event.records,
                    state.projectedSequence = event.aggregateSequence, state.lastSuccessfulAt = $now,
                    run.status = 'succeeded', run.projectedAt = $now
                FOREACH (document IN documents | SET document.imported = true)
            )
            FOREACH (_ IN CASE WHEN outcome = 'superseded' THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' THEN [] ELSE [1] END |
                MERGE (receipt:ProcessedMessage {id: event.id})
                ON CREATE SET receipt.projection = $source, receipt.processedAt = $now, receipt.outcome = outcome
            )
            RETURN outcome
            """,
            new
            {
                eventId = snapshot.EventId.ToString("D"), source = snapshot.Source, documentId = snapshot.SourceDocumentId,
                sequence = snapshot.AggregateSequence, now, rebuild
            }, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException($"Le message de la source {snapshot.Source} ne correspond à aucune collection validée.");
    }

    public async Task<bool> NeedsPreventionSnapshotBootstrapAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE size(state.publicReferenceIds) > 0 AND state.acceptedCollectionVersion IS NULL
            RETURN state.id
            """, new { source }, write: false, token);
        return rows.Count != 0;
    }

    public async Task<bool> HasAcceptedRecusalArchiveAsync(string filename, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            MATCH (:SourceDocument {id: state.acceptedDocumentId, filename: $filename, connector: $source})
            RETURN state.id
            """, new { source = PreventionImport.ArchiveSource, filename }, write: false, token);
        return rows.Count > 0;
    }

    public Task<Dictionary<string, object?>[]> PreventionAsync(string source, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            """
            MATCH (state:SourceState)
            WHERE state.id = $source OR ($source = 'recusals' AND state.id = $archiveSource)
            UNWIND state.publicReferenceIds AS sourceId
            MATCH (fact)-[proof:SUPPORTED_BY]->(document:SourceDocument {id: sourceId})
            WHERE (fact:EthicsOpinion OR fact:Recusal) AND NOT EXISTS { MATCH (:Withdrawal {id: fact.id}) }
            WITH fact, proof, document ORDER BY proof.scope IS NULL, document.publishedAt DESC, document.id
            WITH fact, head(collect(proof)) AS preferred, collect(document {.*, locator: proof.locator,
                recordUrl: proof.referenceUrl, excerpt: proof.excerpt,
                nature: CASE WHEN fact:EthicsOpinion THEN 'ethics-opinion' ELSE 'recusal' END}) AS sources
            WHERE $source <> 'recusals' OR any(source IN sources WHERE source.connector = $source)
            RETURN preferred {.*, sources: sources} AS data
            ORDER BY data.date DESC, data.id SKIP $skip LIMIT $limit
            """, new { source, archiveSource = PreventionImport.ArchiveSource, skip, limit }, token);
}
