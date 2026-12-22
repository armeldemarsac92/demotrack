using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Display one name per identity. Each admissible observation remains
// independently addressable, including exercises other than the latest.
internal sealed class FilingIdentityProjection(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task RefreshAsync(Guid[] batches)
    {
        if (batches.Length == 0)
            return;

        // A correction from another adapter may release this filing during
        // delivery. Select its public evidence only after taking the shared lock.
        await db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));
        var affected = (await db.QueryAsync<Guid>(Command("""
            SELECT DISTINCT e.entity_id
            FROM ingestion.filing_edition f
            JOIN ingestion.observation o ON o.batch_id = f.batch_id
            JOIN knowledge.identity_evidence e ON e.observation_id = o.id
            WHERE f.batch_id = ANY(@batches)
            """, new { batches }))).ToArray();
        if (affected.Length == 0)
            return;

        var eligible = await db.QueryAsync<Proof>(Command("""
            SELECT entity_id AS "EntityId", observation_id AS "ObservationId",
                   record_key AS "RecordKey", published_on::timestamp AS "PublishedOn"
            FROM knowledge.current_filing WHERE entity_id = ANY(@affected)
            """, new { affected }));
        var selected = eligible.GroupBy(e => e.EntityId)
            .Select(g => g.OrderByDescending(e => e.PublishedOn).ThenBy(e => e.RecordKey, StringComparer.Ordinal).First())
            .Select(e => e.ObservationId).ToArray();
        await db.ExecuteAsync(Command("""
            DELETE FROM read_model.projected_identity
            WHERE entity_id = ANY(@affected) AND NOT (observation_id = ANY(@selected));

            INSERT INTO read_model.projected_identity (
                entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
                source, source_entity_id, revision, document_id, document_key)
            SELECT f.entity_id, 'organization', btrim(org.display_name), org.normalized_name, o.id,
                   o.external_id, o.source_record_id, f.source, f.source_entity_id, f.revision,
                   f.document_id, f.record_key
            FROM knowledge.current_filing f
            JOIN ingestion.organization_observation org USING (observation_id)
            JOIN ingestion.observation o ON o.id = f.observation_id
            WHERE f.observation_id = ANY(@selected)
            ON CONFLICT (entity_id) DO NOTHING
            """, new { affected, selected }));
    }

    private CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

    private sealed record Proof(Guid EntityId, long ObservationId, string RecordKey, DateTime? PublishedOn);
}
