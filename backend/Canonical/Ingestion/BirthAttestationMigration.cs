using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// Only metadata from the admitted proof is needed to recover an origin.
internal sealed record RecordedBirth(long ObservationId, string Source, string Url, string DocumentKey,
    string ExternalId, string Locator, string BirthLocator, string? Authority, string? Identifier, bool? IsPrimary);

internal static class BirthAttestationMigration
{
    internal static async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, CommandDefinition schema,
        CancellationToken token)
    {
        // Withdrawals can touch the table first. A projection may already own
        // the resolution lock. Never block on one while holding the other.
        const string point = "birth_locks";
        await tx.SaveAsync(point, token);
        var acquire = new CommandDefinition(
            "LOCK TABLE ingestion.person_birth_date IN ACCESS EXCLUSIVE MODE; " + IdentityOperations.TryResolutionLock,
            transaction: tx, commandTimeout: 120, cancellationToken: token);
        while (!await db.ExecuteScalarAsync<bool>(acquire))
        {
            await tx.RollbackAsync(point, token);
            await db.ExecuteAsync(new CommandDefinition(IdentityOperations.ResolutionLock, transaction: tx,
                commandTimeout: 120, cancellationToken: token));
            await tx.RollbackAsync(point, token);
        }
        await tx.ReleaseAsync(point, token);
        await db.ExecuteAsync(schema);
        await RestoreAsync(db, tx, token);
    }

    internal static async Task RestoreAsync(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
    {
        var records = await db.QueryAsync<RecordedBirth>(new CommandDefinition("""
            SELECT birth.observation_id AS ObservationId, batch.source, document.url, document.external_id AS DocumentKey,
                   proof.external_id AS ExternalId, proof.locator, birth.locator AS BirthLocator,
                   entry.authority, entry.identifier, entry.is_primary AS IsPrimary
            FROM ingestion.person_birth_date birth
            JOIN ingestion.observation proof ON proof.id = birth.observation_id
            JOIN ingestion.batch batch ON batch.id = proof.batch_id
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
            JOIN ingestion.document document ON document.id = coalesce(linked.document_id, batch.document_id)
            LEFT JOIN ingestion.person_registration entry ON entry.observation_id = proof.id
            WHERE birth.original_authority IS NULL AND proof.assertion_kind = 'official_record'
            """, transaction: tx, cancellationToken: token));

        var mapped = new List<(long Id, AttestationOrigin Origin)>();
        foreach (var record in records)
        {
            var adapter = SourceCatalog.Find(record.Source);
            if (adapter?.RestoreBirthOrigin?.Invoke(record) is { } origin)
                mapped.Add((record.ObservationId, origin));
        }

        if (mapped.Count > 0)
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.person_birth_date birth
                SET original_authority = origin.authority, original_reference = origin.reference, is_original = origin.is_original
                FROM unnest(@ids, @authorities, @references, @originals) AS origin(id, authority, reference, is_original)
                WHERE birth.observation_id = origin.id
                """, new
            {
                ids = mapped.Select(item => item.Id).ToArray(),
                authorities = mapped.Select(item => item.Origin.Authority).ToArray(),
                references = mapped.Select(item => item.Origin.Reference).ToArray(),
                originals = mapped.Select(item => item.Origin.IsOriginal).ToArray()
            }, tx, cancellationToken: token));

        // Retire unsupported links before exposing the new schema, including
        // decisions from an adapter that cannot recover any original evidence.
        await PersonRecordResolution.RefreshAsync(db, tx, ProjectionChange.Anchors, "rebuild_repair", token);
    }
}
