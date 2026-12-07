using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private sealed record InternalEvidenceCapture(string CollectionId, SourceDocument Document, string Fingerprint,
        string Payload, int Count, string? PersonId = null, string? BiographyUrl = null, long? Revision = null);

    public Task<bool> AcceptWikidataEvidenceAsync(string runId, IReadOnlyList<WikidataSnapshot> snapshots, string now,
        CancellationToken token) =>
        AcceptInternalEvidenceAsync(WikidataConnector.Source, runId, snapshots.Select(snapshot => new InternalEvidenceCapture(
            $"{WikidataConnector.Source}:{snapshot.Qid}", snapshot.Document,
            snapshot.Revision.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(snapshot),
            snapshot.Statements.Count, $"biographies:person:{snapshot.BiographyId}", snapshot.BiographyUrl, snapshot.Revision))
            .ToArray(), now, token);

    public Task<bool> AcceptCadaEvidenceAsync(string runId, CadaSubmission submission, string now, CancellationToken token)
    {
        // A corrected transcription can describe the same file. Collection time is excluded from its identity.
        var payload = JsonSerializer.Serialize(submission with { Document = submission.Document with { CollectedAt = "" } });
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        return AcceptInternalEvidenceAsync(CadaConnector.Source, runId,
            [new(submission.CollectionId, submission.Document, fingerprint, payload, submission.Assertions.Count)], now, token);
    }

    private async Task<bool> AcceptInternalEvidenceAsync(string source, string runId,
        IReadOnlyList<InternalEvidenceCapture> captures, string now, CancellationToken token)
    {
        foreach (var capture in captures)
            await WriteDocumentAsync(source, runId, capture.Document, token);

        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: $source})
            CALL (run) {
                UNWIND $captures AS capture
                MATCH (document:SourceDocument {id: capture.documentId, connector: $source})
                MERGE (run)-[:USED]->(document)
                WITH run, capture, document
                WHERE capture.personId IS NULL OR NOT EXISTS { MATCH (:Withdrawal {id: capture.personId}) }
                MERGE (collection:InternalEvidenceCollection {id: capture.collectionId})
                ON CREATE SET collection.source = $source, collection.personId = capture.personId
                WITH run, capture, document, collection, head(COLLECT {
                    MATCH (state:SourceState {id: 'biographies'}), (person:Person {id: capture.personId})
                    MATCH (person)-[:HELD]->(:Position)-[:SUPPORTED_BY]->(anchor:SourceDocument {url: capture.biographyUrl})
                    WHERE anchor.id IN state.currentDocumentIds
                    RETURN DISTINCT anchor.id ORDER BY anchor.id
                }) AS anchorId
                WHERE (collection.fingerprint IS NULL OR collection.fingerprint <> capture.fingerprint
                    OR coalesce(collection.anchorId, '') <> coalesce(anchorId, ''))
                    AND (collection.revision IS NULL OR capture.revision >= collection.revision)
                WITH run, capture, document, collection, anchorId, coalesce(collection.sequence, 0) + 1 AS sequence,
                    CASE WHEN collection.sequence IS NULL THEN 'bootstrap' ELSE 'live' END AS mode
                SET collection.fingerprint = capture.fingerprint, collection.revision = capture.revision,
                    collection.anchorId = anchorId, collection.sequence = sequence, collection.payload = capture.payload,
                    collection.eventId = capture.eventId
                CREATE (event:DomainEvent {
                    id: capture.eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'InternalEvidenceCollection', aggregateId: collection.id, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: capture.observedAt, recordedAt: $now, sourcePublishedAt: capture.publishedAt,
                    idempotencyKey: collection.id + ':' + toString(sequence), partitionKey: collection.id, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode,
                    records: capture.count, traceParent: $traceParent, traceState: $traceState
                })
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (run)-[:VALIDATED]->(event)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
                RETURN count(event) AS accepted
            }
            SET state.owner = null, state.leaseUntil = null, state.internalOnly = true,
                run.finishedAt = $now, run.status = CASE WHEN accepted = 0 THEN 'unchanged' ELSE 'accepted' END,
                run.received = $candidates, run.valid = $candidates, run.unresolved = $candidates,
                run.rejected = 0, run.duplicates = 0
            RETURN accepted
            """,
            new
            {
                source, runId, now, candidates = captures.Sum(capture => capture.Count),
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                captures = captures.Select(capture => new Dictionary<string, object?>
                {
                    ["eventId"] = Guid.NewGuid().ToString("D"), ["collectionId"] = capture.CollectionId,
                    ["documentId"] = capture.Document.Id, ["observedAt"] = capture.Document.CollectedAt,
                    ["publishedAt"] = capture.Document.PublishedAt,
                    ["fingerprint"] = capture.Fingerprint, ["payload"] = capture.Payload, ["count"] = capture.Count,
                    ["personId"] = capture.PersonId, ["biographyUrl"] = capture.BiographyUrl, ["revision"] = capture.Revision
                }).ToArray()
            }, write: true, token);
        return (long?)rows.SingleOrDefault()?["accepted"] is { } accepted
            ? accepted == 0
            : throw new InvalidOperationException($"La validation de la source {source} a perdu son verrou.");
    }

    public async Task<string> ProjectInternalEvidenceAsync(SourceSnapshotValidated message, string now,
        CancellationToken token, bool rebuild = false, TimeSpan? timeout = null)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["eventId"] = message.EventId.ToString("D"), ["source"] = message.Source,
            ["documentId"] = message.SourceDocumentId, ["sequence"] = message.AggregateSequence,
            ["now"] = now, ["rebuild"] = rebuild
        };
        // A newer acceptance may replace this payload. The writer checks the head again under the source lock.
        var rows = await ExecuteAsync(FindInternalEvidenceEvent +
            """

            RETURN collection.payload AS payload, collection.eventId = event.id AS isHead,
                EXISTS { MATCH (:Withdrawal {id: collection.personId}) } AS withdrawn
            """, parameters, write: false, token, timeout);
        var capture = rows.SingleOrDefault() ?? throw UnrecognizedEvidenceEvent(message.Source);
        var payload = (bool)capture["isHead"] ? capture["payload"] as string : null;
        if ((bool)capture["isHead"] && payload is null && !(bool)capture["withdrawn"])
            throw new InvalidDataException("La capture privée validée est manquante.");

        var project = message.Source switch
        {
            WikidataConnector.Source => PrepareWikidataProjection(payload, parameters),
            CadaConnector.Source => PrepareCadaProjection(payload, parameters),
            _ => throw UnrecognizedEvidenceEvent(message.Source)
        };
        rows = await ExecuteAsync(FindInternalEvidenceEvent +
            """

            MATCH (state:SourceState {id: $source}), (run:ImportRun {id: event.importRunId, source: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, collection, state, run
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, document, collection, state, run,
                CASE WHEN NOT $rebuild AND processed IS NOT NULL THEN 'duplicate'
                    WHEN collection.eventId <> event.id THEN 'superseded'
                    WHEN $rebuild THEN 'rebuilt'
                    ELSE 'projected' END AS outcome
            CALL (document, collection, event, outcome) {
                WITH document, collection, event, outcome
                WHERE outcome IN ['projected', 'rebuilt']
            """ + "\n" + project + "\n" +
            """
            }
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET collection.projectedSequence = event.aggregateSequence, state.lastSuccessfulAt = $now
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (processed:ProcessedMessage {id: event.id})
                ON CREATE SET processed.projection = $source, processed.processedAt = $now, processed.outcome = outcome
            )
            WITH run, outcome
            CALL (run) {
                WITH run WHERE run.status = 'accepted' AND NOT EXISTS {
                    MATCH (run)-[:VALIDATED]->(related:DomainEvent)
                    WHERE NOT EXISTS { MATCH (:ProcessedMessage {id: related.id}) }
                }
                SET run.status = CASE WHEN EXISTS {
                    MATCH (run)-[:VALIDATED]->(related:DomainEvent)
                    MATCH (mark:ProcessedMessage {id: related.id})
                    WHERE mark.outcome IN ['projected', 'rebuilt']
                } THEN 'succeeded' ELSE 'superseded' END, run.projectedAt = $now
            }
            RETURN outcome
            """, parameters, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string ?? throw UnrecognizedEvidenceEvent(message.Source);
    }

    public async Task<bool> RebuildInternalEvidenceAsync(string source, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (collection:InternalEvidenceCollection {source: $source})
            MATCH (event:DomainEvent {id: collection.eventId, source: $source})
            RETURN event.id AS id, event.sourceDocumentId AS documentId, event.aggregateSequence AS sequence
            ORDER BY collection.id
            """, new { source }, write: false, token);
        var rebuilt = false;
        foreach (var row in rows)
        {
            var message = new SourceSnapshotValidated(Guid.ParseExact((string)row["id"], "D"), source,
                (string)row["documentId"], (long)row["sequence"]);
            rebuilt |= await ProjectInternalEvidenceAsync(message, now, token, rebuild: true) == "rebuilt";
        }
        return rebuilt;
    }

    private const string FindInternalEvidenceEvent = """
        MATCH (event:DomainEvent {id: $eventId, source: $source, eventType: 'SourceSnapshotValidated',
            schemaVersion: 1, aggregateType: 'InternalEvidenceCollection', aggregateSequence: $sequence,
            sourceDocumentId: $documentId})-[:BASED_ON]->(document:SourceDocument {id: $documentId, connector: $source})
        MATCH (collection:InternalEvidenceCollection {id: event.aggregateId, source: $source})
        """;

    private static InvalidDataException UnrecognizedEvidenceEvent(string source) =>
        new($"Le message de la source {source} ne correspond à aucun événement interne validé.");
}
