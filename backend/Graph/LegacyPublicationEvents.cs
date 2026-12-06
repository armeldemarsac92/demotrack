namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const int LegacyPublicationEventVersion = 1;

    public async Task<long> MigrateLegacyPublicationEventsAsync(string source, string now, CancellationToken token)
    {
        var candidates = source switch
        {
            "jorf" => """
                MATCH (document:SourceDocument {connector: 'jorf', imported: true})
                """,
            "decp" => """
                UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
                MATCH (document:SourceDocument {id: priorId, connector: 'decp', imported: true, decpIdentifiersValidated: true})
                WHERE NOT EXISTS {
                    MATCH (month:DecpMonth {filename: document.filename}) WHERE month.acceptedDocumentId IS NOT NULL
                }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        // The successful run also attests to archives that yielded no public facts.
        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState {id: $source})
            WHERE coalesce(state.legacyPublicationEventVersion, 0) < $migrationVersion
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE coalesce(state.legacyPublicationEventVersion, 0) < $migrationVersion
            CALL (state) {
                {{candidates}}
                WITH DISTINCT state, document
                WHERE document.sha256 IS NOT NULL AND NOT EXISTS {
                    MATCH (:DomainEvent {source: $source, eventType: 'SourceSnapshotValidated'})-[:BASED_ON]->(document)
                }
                CALL (document) {
                    MATCH (run:ImportRun {source: $source, status: 'succeeded'})-[:USED]->(document)
                    WHERE run.received > 0 AND run.valid >= 0 AND run.finishedAt IS NOT NULL
                    RETURN run ORDER BY run.finishedAt DESC, run.id DESC LIMIT 1
                }
                WITH state, document, run ORDER BY run.finishedAt, document.id
                RETURN collect({document: document, run: run}) AS publications
            }
            WITH state, publications, coalesce(state.acceptedSequence, 0) AS previousSequence
            CALL (state, publications, previousSequence) {
                UNWIND range(0, size(publications) - 1) AS i
                WITH state, publications[i].document AS document, publications[i].run AS run,
                    previousSequence + i + 1 AS sequence
                CREATE (event:DomainEvent {
                    id: randomUUID(), eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: $source, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: coalesce(document.collectedAt, run.startedAt), recordedAt: $now,
                    sourcePublishedAt: coalesce(document.publishedAt, run.publishedAt),
                    idempotencyKey: CASE WHEN $source = 'jorf' THEN document.id ELSE $source + ':' + toString(sequence) END,
                    partitionKey: $source, correlationId: run.id, producerVersion: '1', derivationRuleVersion: '1',
                    reconciliationMode: 'bootstrap', migrationVersion: $migrationVersion,
                    legacySourceHead: $source = 'decp' AND coalesce(state.currentDocumentId = document.id, false),
                    records: run.valid, contracts: run.contracts
                })
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
                FOREACH (_ IN CASE WHEN $source = 'decp' THEN [1] ELSE [] END |
                    MERGE (month:DecpMonth {filename: document.filename})
                    SET month.acceptedDocumentId = document.id, month.acceptedSequence = sequence,
                        month.projectedSequence = coalesce(month.projectedSequence, 0)
                )
                RETURN count(event) AS migrated
            }
            FOREACH (_ IN CASE WHEN migrated > 0 THEN [1] ELSE [] END |
                SET state.acceptedSequence = previousSequence + migrated
            )
            FOREACH (_ IN CASE WHEN $source = 'jorf' AND migrated > 0 THEN [1] ELSE [] END |
                SET state.pendingProjections = coalesce(state.pendingProjections, 0) + migrated,
                    state.acceptedPublishedAt = coalesce(state.acceptedPublishedAt, state.publishedAt),
                    state.lastAcceptedAt = $now
            )
            SET state.legacyPublicationEventVersion = $migrationVersion
            RETURN migrated
            """, new { source, now, migrationVersion = LegacyPublicationEventVersion }, write: true, token);
        return rows.Count == 0 ? 0 : (long)rows.Single()["migrated"];
    }
}
