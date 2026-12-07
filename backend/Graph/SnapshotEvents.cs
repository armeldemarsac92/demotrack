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
                ["unresolved"] = snapshot.Positions.Count, ["contradictoryIdentifiers"] = snapshot.ContradictoryIdentifiers
            }, token, organizations: snapshot.Organizations.Count, hierarchyLinks: snapshot.Hierarchy.Count);

    private async Task<int> AcceptSnapshotAsync(string source, string runId, SourceDocument sourceDocument, bool unchanged,
        string now, string? sourcePublishedAt, int? positions, Dictionary<string, object?> counts,
        CancellationToken token, int? organizations = null, int? hierarchyLinks = null, long? records = null,
        string? exportLastModified = null, string? collectionVersion = null,
        (string Source, string DocumentId)? parliamentaryActors = null, object? agas = null)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var rows = await ExecuteAsync(
            $$"""
            {{(agas is null ? "" : LockSenatForAgas)}}
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: $source}), (document:SourceDocument {id: $documentId, connector: $source})
            OPTIONAL MATCH (actorState:SourceState {id: $actorSource})
            FOREACH (_ IN CASE WHEN actorState IS NULL THEN [] ELSE [1] END |
                SET actorState.lockVersion = coalesce(actorState.lockVersion, 0) + 1)
            WITH state, run, document, actorState
            OPTIONAL MATCH (actors:SourceDocument {id: $actorDocumentId, connector: $actorSource, imported: true})
            WITH state, run, document, actorState, actors
            WHERE $actorSource IS NULL OR (actors IS NOT NULL AND actorState.currentDocumentId = actors.id
                AND coalesce(actorState.acceptedSequence, 0) = coalesce(actorState.projectedSequence, 0)
                AND (actorState.acceptedDocumentId IS NULL OR actorState.acceptedDocumentId = actors.id))
            WITH state, run, document, actors, coalesce(state.acceptedSequence, 0) + 1 AS sequence,
                CASE WHEN state.acceptedSequence IS NULL THEN 'bootstrap' ELSE 'live' END AS mode,
                coalesce($sourcePublishedAt, state.latestObservedPublishedAt, state.acceptedPublishedAt,
                    state.publishedAt) AS latestObservedPublishedAt
            FOREACH (_ IN CASE WHEN $unchanged THEN [] ELSE [1] END |
                SET state.acceptedDocumentId = document.id, state.acceptedSequence = sequence,
                    state.acceptedPublishedAt = $sourcePublishedAt, state.lastAcceptedAt = $now,
                    state.acceptedOrganizations = $organizations, state.acceptedPositions = $positions,
                    state.acceptedHierarchyLinks = $hierarchyLinks, state.acceptedRecords = $records,
                    state.acceptedCollectionVersion = $collectionVersion
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: $source, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: $observedAt, recordedAt: $now, sourcePublishedAt: $sourcePublishedAt,
                    idempotencyKey: $source + ':' + toString(sequence), partitionKey: $source, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode,
                    organizations: $organizations, positions: $positions, hierarchyLinks: $hierarchyLinks,
                    records: $records, exportLastModified: $exportLastModified, collectionVersion: $collectionVersion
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
            FOREACH (_ IN CASE WHEN actors IS NULL THEN [] ELSE [1] END |
                MERGE (run)-[:USED]->(actors))
            {{(agas is null ? "" : AgasStage)}}
            RETURN run.id AS id, run.valid AS valid
            """,
            new
            {
                source, runId, eventId, documentId = sourceDocument.Id, now, unchanged, sourcePublishedAt,
                observedAt = sourceDocument.CollectedAt,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                counts, organizations, positions, hierarchyLinks, records, exportLastModified, collectionVersion,
                actorSource = parliamentaryActors?.Source, actorDocumentId = parliamentaryActors?.DocumentId, agas
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException(parliamentaryActors is null
                ? $"La validation de la source {source} a perdu son verrou."
                : $"Le bail ou le référentiel parlementaire projeté a changé pendant la validation de {source}.");
        }
        activity?.SetTag("source", source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", sourceDocument.Id);
        return Convert.ToInt32(rows.Single()["valid"]);
    }

    public async Task<string> ProjectSnapshotAsync(SourceSnapshotValidated snapshot, string now,
        CancellationToken token, bool rebuild = false, TimeSpan? timeout = null)
    {
        var rows = await ExecuteAsync(
            $$"""
            {{(snapshot.Source == SenatAgasConnector.Source ? LockSenatForAgas : "")}}
            MATCH (event:DomainEvent {id: $eventId, source: $source, eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {id: $documentId, connector: $source})
            WHERE event.sourceDocumentId = document.id AND event.aggregateSequence = $sequence
            MATCH (state:SourceState {id: $source}), (run:ImportRun {id: event.importRunId, source: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, run, state
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, document, run, state,
                CASE WHEN $rebuild AND state.acceptedSequence <> event.aggregateSequence THEN 'superseded'
                    WHEN NOT $rebuild AND processed IS NOT NULL THEN 'duplicate'
                    WHEN NOT $rebuild AND coalesce(state.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                    // A more recent collection can already have removed a declaration or biography.
                    WHEN ($source IN ['hatvp', '{{SenatAgasConnector.Source}}'] OR $source IN $biographySources)
                        AND state.acceptedSequence > event.aggregateSequence THEN 'superseded'
                    {{(snapshot.Source == SenatAgasConnector.Source ? AgasAwaitingReference : "")}}
                    WHEN $rebuild THEN 'rebuilt'
                    ELSE 'projected' END AS outcome
            CALL (document, outcome) {
                WITH document, outcome
                WHERE $source IN $biographySources AND outcome IN ['projected', 'rebuilt']
                MATCH (document)-[:HAS_BIOGRAPHY_NOTICE]->(notice:SourceDocument {connector: $source})
                RETURN collect(notice) AS biographyNotices
            }
            WITH event, document, run, state, outcome, biographyNotices
            WHERE NOT $source IN $biographySources OR NOT outcome IN ['projected', 'rebuilt']
                OR size(biographyNotices) = event.records
            CALL (biographyNotices) {
                UNWIND biographyNotices AS notice
                MATCH (position:Position)-[proof:SUPPORTED_BY]->(notice)
                SET position.sector = proof.sector
                RETURN count(*) AS biographyPositions
            }
            CALL (document, state, outcome) {
                WITH document, state, outcome
                WHERE $source = 'dila' AND outcome = 'projected'
                MATCH (person:Person)-[:HELD]->(position:Position)-[role:SUPPORTED_BY]->(document)
                MATCH (position)-[:AT]->(:Organization)-[:DESCRIBED_BY]->(organization:OrganizationRecord {documentId: document.id})
                WHERE toLower(position.title) STARTS WITH 'ministre' AND role.locator IS NOT NULL
                    AND (organization.website = 'https://www.ecologie.gouv.fr'
                        OR organization.website STARTS WITH 'https://www.ecologie.gouv.fr/')
                    AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                    AND NOT EXISTS { MATCH (:Withdrawal {id: position.id}) }
                    AND NOT EXISTS { MATCH (position)-[:SUPPORTED_BY]->(:SourceDocument {id: state.currentDocumentId}) }
                RETURN count(*) > 0 AS newEcologieRole
            }
            CALL (outcome) {
                WITH outcome WHERE outcome = 'projected' AND $source = 'senat'
                MATCH (schedule:SourceSchedule {id: '{{SenatAgasConnector.Source}}'})
                SET schedule.requestedAt = datetime.realtime('+00:00'),
                    schedule.consecutiveFailures = CASE WHEN schedule.lastFailure = 'awaiting_reference'
                        THEN 0 ELSE schedule.consecutiveFailures END
            }
            {{(snapshot.Source == SenatAgasConnector.Source ? AgasProject : "")}}
            CALL (document, state, outcome, biographyNotices) {
                WITH document, state, outcome, biographyNotices
                WHERE outcome IN ['projected', 'rebuilt'] AND NOT $source IN $voteSources AND NOT coalesce(state.internalOnly, false)
                WITH CASE WHEN $source IN $biographySources THEN [notice IN biographyNotices | notice.id]
                    ELSE [document.id] END AS incoming,
                    CASE WHEN $source IN $biographySources THEN state.currentDocumentIds
                        WHEN state.currentDocumentId IS NOT NULL THEN [state.currentDocumentId] END AS current
                WITH incoming, CASE WHEN size(current) > 0 AND all(id IN current WHERE EXISTS {
                    MATCH (:SourceDocument {id: id, connector: $source, imported: true})
                }) THEN current END AS knownOutgoing
                CALL (state, knownOutgoing) {
                    WITH state, knownOutgoing
                    WHERE ($rebuild OR knownOutgoing IS NULL) AND state.projectedSequence > 0
                    MATCH (prior:DomainEvent {
                        idempotencyKey: $source + ':' + toString(state.projectedSequence),
                        source: $source, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                        aggregateSequence: state.projectedSequence
                    })-[:BASED_ON]->(previous:SourceDocument {connector: $source, imported: true})
                    MATCH (:ImportRun {id: prior.importRunId, source: $source, status: 'succeeded'})
                    WHERE prior.sourceDocumentId = previous.id
                    WITH prior, CASE WHEN $source IN $biographySources THEN COLLECT {
                        MATCH (previous)-[:HAS_BIOGRAPHY_NOTICE]->(notice:SourceDocument {connector: $source, imported: true})
                        RETURN DISTINCT notice.id
                    } ELSE [previous.id] END AS recovered
                    WHERE NOT $source IN $biographySources OR size(recovered) = prior.records
                    RETURN collect(recovered) AS priorScopes
                }
                WITH incoming, coalesce(CASE WHEN size(priorScopes) = 1 THEN head(priorScopes) END, knownOutgoing) AS outgoing
                CALL (state, outcome, outgoing) {
                    WITH state, outcome, outgoing
                    WHERE outgoing IS NULL AND (outcome = 'rebuilt' OR state.projectedSequence > 0)
                    {{RestartIdentityCandidateBootstrap}}
                }
                WITH incoming, coalesce(outgoing, []) AS outgoing
                WITH CASE WHEN $source IN $biographySources AND NOT $rebuild THEN
                    [id IN incoming WHERE NOT id IN outgoing] + [id IN outgoing WHERE NOT id IN incoming]
                    ELSE incoming + outgoing END AS documents
                {{QueueIdentityCandidateDocuments}}
            }
            FOREACH (_ IN CASE WHEN $source IN $biographySources AND outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentIds = [notice IN biographyNotices | notice.id]
                FOREACH (notice IN biographyNotices |
                    SET notice.imported = true
                    MERGE (run)-[:USED]->(notice))
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentId = document.id,
                    state.publishedAt = coalesce(event.sourcePublishedAt, document.publishedAt),
                    state.projectedSequence = event.aggregateSequence, state.lastSuccessfulAt = $now,
                    state.organizations = coalesce(event.organizations, state.organizations),
                    state.positions = coalesce(event.positions, state.positions),
                    state.hierarchyLinks = coalesce(event.hierarchyLinks, state.hierarchyLinks),
                    state.records = coalesce(event.records, state.records),
                    state.collectionVersion = CASE
                        WHEN $source IN $biographySources THEN coalesce(event.collectionVersion, document.sha256)
                        ELSE coalesce(event.collectionVersion, state.collectionVersion) END,
                    state.exportLastModified = coalesce(event.exportLastModified, state.exportLastModified),
                    document.imported = true,
                    document.versionUpdatedAt = CASE WHEN $source IN $voteSources
                        THEN coalesce(event.exportLastModified, document.versionUpdatedAt) ELSE document.versionUpdatedAt END,
                    document.exportLastModified = CASE WHEN $source IN $voteSources THEN document.exportLastModified
                        ELSE coalesce(event.exportLastModified, document.exportLastModified) END,
                    run.status = 'succeeded', run.projectedAt = $now
            )
            FOREACH (_ IN CASE WHEN outcome = 'superseded' AND NOT $rebuild THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome = 'projected' AND
                ($source IN ['dila', 'hatvp', 'lobbying'] OR
                    ($source IN $biographySources AND $source <> '{{BercyBiographyConnector.Source}}')) THEN [1] ELSE [] END |
                MERGE (schedule:SourceSchedule {id: 'entreprises'})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
                    schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            FOREACH (target IN (CASE
                WHEN outcome = 'projected' AND $source = 'senat' THEN ['identity', 'biographies', 'hatvp-parliament-proofs']
                WHEN outcome = 'projected' AND $source = 'hatvp' THEN ['identity', 'hatvp-parliament-proofs',
                    '{{HatvpBodaccSource}}', '{{HatvpMunicipalRegistryConnector.Source}}']
                WHEN outcome = 'projected' AND $source = 'assemblee' THEN ['identity', 'hatvp-parliament-proofs']
                WHEN outcome = 'projected' AND $source IN ['biographies', 'dila'] THEN ['identity']
                ELSE [] END) + (CASE WHEN newEcologieRole THEN [$ecologieSource] ELSE [] END) |
                MERGE (schedule:SourceSchedule {id: target})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = CASE target
                        WHEN 'biographies' THEN 30 WHEN $ecologieSource THEN 7 ELSE 1 END,
                    schedule.consecutiveFailures = 0, schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            FOREACH (_ IN CASE WHEN outcome IN ['duplicate', 'awaiting-reference'] OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (processed:ProcessedMessage {id: event.id})
                ON CREATE SET processed.projection = $source, processed.processedAt = $now, processed.outcome = outcome
            )
            RETURN outcome
            """,
            new
            {
                eventId = snapshot.EventId.ToString("D"), source = snapshot.Source, documentId = snapshot.SourceDocumentId,
                sequence = snapshot.AggregateSequence, now, rebuild, biographySources = BiographySources,
                ecologieSource = EcologieBiographyConnector.Source,
                voteSources = new[] { AssembleeVotes.Source, SenatVotes.Source }
            }, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException($"Le message de la source {snapshot.Source} ne correspond à aucun événement validé.");
    }

    public async Task<bool> RebuildSnapshotProjectionAsync(string source, string now, CancellationToken token)
    {
        if (source is JorfConnector.Source or DecpConnector.Source)
        {
            await MigrateLegacyPublicationEventsAsync(source, now, token);
        }

        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            MATCH (event:DomainEvent {source: $source, eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {connector: $source})
            WHERE event.sourceDocumentId = document.id AND (
                $source = 'jorf' OR
                ($source = 'decp' AND EXISTS {
                    MATCH (:DecpMonth {filename: document.filename, acceptedSequence: event.aggregateSequence,
                        acceptedDocumentId: document.id})
                }) OR
                (NOT $source IN ['decp', 'jorf'] AND event.aggregateSequence = state.acceptedSequence))
            RETURN event.id AS id, event.sourceDocumentId AS documentId, event.aggregateSequence AS sequence
            ORDER BY sequence
            """, new { source }, write: false, token);
        var rebuilt = false;
        foreach (var row in rows)
        {
            var snapshot = new SourceSnapshotValidated(Guid.ParseExact((string)row["id"], "D"), source,
                (string)row["documentId"], (long)row["sequence"]);
            var outcome = source switch
            {
                JorfConnector.Source => await ProjectJorfArchiveAsync(snapshot, now, token, rebuild: true),
                DecpConnector.Source => await ProjectDecpSnapshotAsync(snapshot, now, token, rebuild: true),
                EthicsConnector.Source or RecusalConnector.Source or PreventionImport.ArchiveSource =>
                    await ProjectPreventionAsync(snapshot, now, token, rebuild: true),
                _ => await ProjectSnapshotAsync(snapshot, now, token, rebuild: true)
            };
            rebuilt |= outcome == "rebuilt";
        }
        return rebuilt;
    }
}
