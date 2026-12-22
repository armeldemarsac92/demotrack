using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// The first mapping grouped proofs in a selection manifest. Retain the
// original observation keys, receipts and URLs while separating their clocks.
internal sealed class FilingMigration(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task ApplyAsync(string source, string mapping, Func<string, int> nativeRevision)
    {
        var batches = (await db.QueryAsync<Receipt>(Command("""
            SELECT b.id AS "BatchId", b.revision, publication.batch_id IS NOT NULL OR EXISTS (
                SELECT FROM events.event_journal j JOIN events.consumer_receipts r USING (event_id)
                WHERE j.import_id = b.id AND r.consumer_name = @consumer
            ) AS "Delivered"
            FROM ingestion.batch b
            JOIN ingestion.document manifest ON manifest.id = b.document_id
            LEFT JOIN knowledge.snapshot_publication publication ON publication.batch_id = b.id
            WHERE b.source = @source AND b.publication_scope = ''
              AND (manifest.version = @mapping OR starts_with(manifest.version, @mapping || ':correction:'))
            """, new { source, mapping, consumer = IdentityProjection.ConsumerName }))).ToDictionary(b => b.BatchId);
        if (batches.Count == 0)
            return;

        var ids = batches.Keys.ToArray();
        var documents = await db.QueryAsync<Attachment>(Command("""
            SELECT o.batch_id AS "BatchId", d.id AS "DocumentId", d.external_id AS "RecordKey", d.version
            FROM ingestion.observation o JOIN ingestion.observation_document l ON l.observation_id = o.id
            JOIN ingestion.document d ON d.id = l.document_id AND d.source = @source
            WHERE o.batch_id = ANY(@ids)
            """, new { ids, source }));
        var editions = documents.Select(d => new { Document = d, Native = nativeRevision(d.Version), Batch = batches[d.BatchId] }).ToList();
        var current = editions.GroupBy(e => e.Document.RecordKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(e => e.Native).ThenByDescending(e => e.Batch.Delivered)
                .ThenByDescending(e => e.Batch.Revision).First().Document).ToHashSet();
        var delivered = batches.Values.Where(b => b.Delivered).Select(b => b.BatchId).ToArray();
        await db.ExecuteAsync(Command("""
            DELETE FROM knowledge.source_projection p USING ingestion.batch b
            WHERE b.id = ANY(@ids) AND (p.source, p.revision) = (b.source, b.revision);

            UPDATE ingestion.batch SET publication_scope = @prefix || id::text, native_publication = true
            WHERE id = ANY(@ids);

            INSERT INTO ingestion.source_scope (source, scope, revision)
            SELECT source, publication_scope, revision FROM ingestion.batch WHERE id = ANY(@ids);
            INSERT INTO knowledge.scope_projection (source, scope, revision)
            SELECT source, publication_scope, revision FROM ingestion.batch WHERE id = ANY(@delivered);

            INSERT INTO ingestion.filing_edition
                (source, record_key, native_revision, document_id, batch_id, active, revoked, confirmed_at)
            SELECT @source, entry.*, false, greatest(b.accepted_at, b.last_confirmed_at)
            FROM unnest(@keys::text[], @native::bigint[], @documents::bigint[], @batches::uuid[], @active::boolean[])
                entry(record_key, native_revision, document_id, batch_id, active)
            JOIN ingestion.batch b ON b.id = entry.batch_id;
            SELECT set_config('demotrack.fact_origin', 'batch_rebuild', true);
            """, new
        {
            source,
            ids,
            delivered,
            prefix = HistoricalFilings.Scope + "receipt:",
            keys = editions.Select(e => e.Document.RecordKey).ToArray(),
            native = editions.Select(e => (long)e.Native).ToArray(),
            documents = editions.Select(e => e.Document.DocumentId).ToArray(),
            batches = editions.Select(e => e.Batch.BatchId).ToArray(),
            active = editions.Select(e => current.Contains(e.Document)).ToArray()
        }));
        await IdentityProjection.RefreshPublishedAsync(db, tx, delivered, token);

        // A superseded delivery can have a receipt but no registry request.
        // Recheck the restored sponsors without replaying their outbox events.
        var numbers = await db.QueryAsync<string>(Command("""
            SELECT DISTINCT claim.siren FROM knowledge.current_filing filing
            JOIN ingestion.organization_siren_claim claim USING (observation_id)
            WHERE filing.batch_id = ANY(@delivered) AND claim.purpose = 'identity'
            """, new { delivered }));
        await new LegalUnitRequestRepository(db, tx, token).RequestTargetsAsync(numbers.ToArray());
    }

    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, commandTimeout: 120, cancellationToken: token);

    private sealed record Receipt(Guid BatchId, long Revision, bool Delivered);
    private sealed record Attachment(Guid BatchId, long DocumentId, string RecordKey, string Version);
}
