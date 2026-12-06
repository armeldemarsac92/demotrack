using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record SourceValidator(string? Etag, string? LastModified);

internal sealed partial class GraphStore
{
    public async Task<SourceValidator?> GetSourceValidatorAsync(string source, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (check:SyncCheck {source: $source, status: 'checked'})
            RETURN check.etag AS etag, check.lastModified AS lastModified
            """,
            new { source }, write: false, token);
        return rows.Count == 0 ? null : new SourceValidator(rows[0]["etag"] as string, rows[0]["lastModified"] as string);
    }

    public async Task RecordSourceCheckAsync(
        string source, string checkedAt, string status, SourceValidator? validator, CancellationToken token)
    {
        await ExecuteAsync(
            """
            MERGE (check:SyncCheck {source: $source})
            SET check.checkedAt = $checkedAt, check.status = $status
            FOREACH (_ IN CASE WHEN $acceptValidator THEN [1] ELSE [] END |
                SET check.etag = $etag, check.lastModified = $lastModified)
            """,
            new { source, checkedAt, status, acceptValidator = validator is not null,
                etag = validator?.Etag, lastModified = validator?.LastModified }, write: true, token);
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

    public async Task<bool> IsBoundToCurrentActorsAsync(string source, string actorSource, CancellationToken token)
    {
        var projectionPrefix = source is AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource
            ? AmendmentAuthorshipVersion : "";
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source}), (actors:SourceState {id: $actorSource})
            WHERE state.currentDocumentId IS NOT NULL
                AND state.collectionVersion = $projectionPrefix + actors.currentDocumentId
            RETURN state.id
            """, new { source, actorSource, projectionPrefix }, write: false, token);
        return rows.Count > 0;
    }

    public Task<Dictionary<string, object?>[]> SyncChecksAsync(CancellationToken token) =>
        MapsAsync("""
            MATCH (check:SyncCheck)
            WHERE NOT check.source STARTS WITH 'entreprises:' AND check.source <> 'recusals-stock'
            RETURN check {.source, .checkedAt, .status} AS data ORDER BY check.source
            """, null, token);
}
