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

    public async Task<bool> NeedsSnapshotBootstrapAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE state.currentDocumentId IS NOT NULL AND NOT EXISTS {
                MATCH (:DomainEvent {idempotencyKey: state.id + ':' + toString(state.acceptedSequence),
                    eventType: 'SourceSnapshotValidated', schemaVersion: 1})
            }
            RETURN state.id
            """, new { source }, write: false, token);
        return rows.Count != 0;
    }

    public async Task<bool> HasAcceptedSnapshotAsync(string source, CancellationToken token, string? documentSuffix = null)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            WHERE state.acceptedDocumentId IS NOT NULL
                AND ($documentSuffix IS NULL OR state.acceptedDocumentId ENDS WITH $documentSuffix)
            RETURN state.id
            """, new { source, documentSuffix }, write: false, token);
        return rows.Count > 0;
    }

    public async Task<string[]> FollowedDecpFilenamesAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (month:DecpMonth)
            RETURN month.filename AS filename
            UNION
            MATCH (state:SourceState {id: 'decp'})
            UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
            MATCH (document:SourceDocument {id: priorId, imported: true})
            RETURN DISTINCT document.filename AS filename
            """, null, write: false, token);
        return rows.Select(row => (string)row["filename"]).ToArray();
    }

    public async Task<string[]> SirensToRefreshAsync(int limit, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            CALL () {
                {{ActiveSnapshot}}
                MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                WHERE {{AttestedOrganizationSiren}} =~ '^[0-9]{9}$' AND {{DocumentedSirenCandidateProof}}
                RETURN {{AttestedOrganizationSiren}} AS siren, organization.id AS organizationId,
                    CASE WHEN document.connector = 'hatvp' AND recordProof.attestedSiren IS NOT NULL THEN 1 ELSE 0 END AS priority
                UNION
                {{DocumentaryEmployerMatches()}}
                RETURN corroboration.siren AS siren, candidateOrganization.id AS organizationId, 1 AS priority
            }
            WITH DISTINCT siren, organizationId, priority ORDER BY organizationId
            WITH siren, collect(DISTINCT organizationId) AS attestedOrganizations, max(priority) AS documentaryPriority
            OPTIONAL MATCH (check:SyncCheck {source: 'entreprises:' + siren})
            OPTIONAL MATCH (legal:LegalIdentityState {siren: siren})
            WITH siren, check, legal, attestedOrganizations, documentaryPriority,
                date(datetime(coalesce(legal.lastObservedAt, check.checkedAt))) AS observedDate
            WHERE CASE WHEN check.status = '{{EntrepriseObservation.NoResult}}' THEN
                    date(datetime(check.checkedAt)) < date.realtime('+00:00')
                    OR check.attestedOrganizations <> attestedOrganizations
                ELSE check.status = 'failed' OR observedDate IS NULL OR observedDate < date.realtime('+00:00')
                    OR coalesce(legal.acceptedOrganizations, []) <> attestedOrganizations
                    OR (legal.acceptedSequence = legal.projectedSequence AND NOT coalesce(legal.diffusionRestricted, false)
                        AND {{MissingCurrentLegalRegistration}})
                    OR (coalesce(legal.projectedSequence, 0) < legal.acceptedSequence AND EXISTS {
                        MATCH (:ProcessedMessage {id: legal.acceptedEventId, outcome: 'unattested'})
                    })
                END
            RETURN siren ORDER BY CASE WHEN documentaryPriority = 1 AND CASE
                WHEN check.status = '{{EntrepriseObservation.NoResult}}' THEN check.attestedOrganizations <> attestedOrganizations
                ELSE coalesce(legal.acceptedOrganizations, []) <> attestedOrganizations END THEN 1 ELSE 0 END DESC,
                coalesce(check.checkedAt, legal.lastObservedAt, ''), siren LIMIT $limit
            """, new { limit }, write: false, token);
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
        MapsAsync($$"""
            CALL () {
                MATCH (check:SyncCheck) RETURN check.source AS source
                UNION
                MATCH (schedule:SourceSchedule) RETURN schedule.id AS source
            }
            WITH source WHERE NOT source STARTS WITH 'entreprises:' AND NOT source STARTS WITH '{{HatvpBodaccSource}}:'
                AND NOT source STARTS WITH '{{HatvpMunicipalRegistryConnector.Source}}:'
                AND NOT source IN ['recusals-stock', 'wikidata', 'identity', 'quality', 'cada', 'inpi',
                    'hatvp-parliament-proofs', '{{SenatAgasConnector.Source}}']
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
