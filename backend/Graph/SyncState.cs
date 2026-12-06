using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record SourceValidator(string? Etag, string? LastModified);

internal sealed partial class GraphStore
{
    public async Task<SourceValidator?> GetSourceValidatorAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (check:SyncCheck {source: $source})
            RETURN check.etag AS etag, check.lastModified AS lastModified
            """,
            new { source }, write: false, token);
        return rows.Count == 0 ? null : new SourceValidator(rows[0]["etag"] as string, rows[0]["lastModified"] as string);
    }

    public async Task<bool> NeedsHatvpSnapshotBootstrapAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'hatvp'})
            WHERE state.currentDocumentId IS NOT NULL AND NOT EXISTS {
                MATCH (:DomainEvent {idempotencyKey: state.id + ':' + toString(state.acceptedSequence),
                    eventType: 'SourceSnapshotValidated', schemaVersion: 1})
            }
            RETURN state.id
            """, null, write: false, token);
        return rows.Count != 0;
    }

    public async Task<bool> HasAcceptedParliamentSnapshotAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE state.acceptedDocumentId IS NOT NULL
            RETURN state.id
            """, new { source }, write: false, token);
        return rows.Count > 0;
    }

    public async Task<string[]> ImportedJorfFilenamesAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {connector: 'jorf', imported: true})
            WHERE NOT document.id CONTAINS ':year:'
            RETURN DISTINCT document.filename AS filename
            """, null, write: false, token);
        return rows.Select(row => (string)row["filename"]).ToArray();
    }

    public async Task<string[]> FollowedDecpFilenamesAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'decp'})
            UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
            MATCH (document:SourceDocument {id: priorId, imported: true})
            RETURN DISTINCT document.filename AS filename
            """, null, write: false, token);
        return rows.Select(row => (string)row["filename"]).ToArray();
    }

    public async Task<string[]> EnrichedSirensAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
            MATCH (organization)-[identity:REGISTERED_AS]->(evidence:SourceDocument {imported: true})
            WHERE record.siren = identity.siren AND {{VisibleOrganization}} AND {{VisibleRecordProof}}
            WITH record.siren AS siren, max(evidence.collectedAt) AS checkedAt
            OPTIONAL MATCH (check:SyncCheck {source: 'entreprises:' + siren})
            RETURN siren ORDER BY coalesce(check.checkedAt, checkedAt), siren LIMIT 100
            """, null, write: false, token);
        return rows.Select(row => (string)row["siren"]).ToArray();
    }

    public async Task<bool> IsAcceptedSnapshotBoundToActorsAsync(string source, string actorDocumentId, CancellationToken token)
    {
        var projectionPrefix = source is AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource
            ? AmendmentAuthorshipVersion : "";
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE state.acceptedDocumentId IS NOT NULL
                AND state.acceptedCollectionVersion = $projectionPrefix + $actorDocumentId
            RETURN state.id
            """, new { source, actorDocumentId, projectionPrefix }, write: false, token);
        return rows.Count > 0;
    }

    public Task<Dictionary<string, object?>[]> SyncChecksAsync(CancellationToken token) =>
        MapsAsync("""
            CALL () {
                MATCH (check:SyncCheck) RETURN check.source AS source
                UNION
                MATCH (schedule:SourceSchedule) RETURN schedule.id AS source
            }
            WITH source WHERE NOT source STARTS WITH 'entreprises:'
                AND NOT source IN ['recusals-stock', 'wikidata', 'cada', 'inpi']
            OPTIONAL MATCH (check:SyncCheck {source: source})
            OPTIONAL MATCH (schedule:SourceSchedule {id: source})
            WITH source, check, schedule, datetime.realtime('+00:00') AS now
            RETURN {source: source, checkedAt: check.checkedAt, status: coalesce(check.status, 'pending'),
                nextDueAt: toString(schedule.nextDueAt), lastAttemptAt: toString(schedule.lastAttemptAt),
                lastSuccessAt: toString(schedule.lastSuccessAt), lastFailureAt: toString(schedule.lastFailureAt),
                lastFailure: schedule.lastFailure, consecutiveFailures: schedule.consecutiveFailures,
                cadenceDays: schedule.cadenceDays,
                scheduleStatus: CASE
                    WHEN schedule.claimId IS NOT NULL AND schedule.leaseUntil > now THEN 'running'
                    WHEN schedule.claimId IS NOT NULL THEN 'interrupted'
                    WHEN schedule.nextDueAt <= now AND schedule.lastOutcome IS NULL THEN 'late'
                    ELSE schedule.lastOutcome END
            } AS data ORDER BY source
            """, null, token);
}
