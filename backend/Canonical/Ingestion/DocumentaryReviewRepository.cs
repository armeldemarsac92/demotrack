using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OfficialNotice(string Source, string PersonKey, string Url);

internal static class DocumentaryReviewRepository
{
    internal static Task<bool> IsVisibleAsync(NpgsqlConnection db, NpgsqlTransaction? transaction,
        OfficialNotice notice, CancellationToken token) => db.QuerySingleAsync<bool>(new CommandDefinition(
        "SELECT ingestion.official_notice_is_public(@PersonKey, @Url, @Source)",
        notice, transaction, cancellationToken: token));

    internal static Task<bool> MatchesAsync(NpgsqlConnection db, NpgsqlTransaction transaction, Guid batchId,
        OfficialNotice notice, CancellationToken token) => db.QuerySingleAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (SELECT FROM ingestion.review_notice WHERE batch_id = @batchId
            AND (source, person_key, url) = (@Source, @PersonKey, @Url))
        """, new { batchId, notice.Source, notice.PersonKey, notice.Url }, transaction, cancellationToken: token));

    internal static Task<string?> LatestDocumentDateAsync(NpgsqlConnection db, NpgsqlTransaction transaction,
        string source, string scope, CancellationToken token) => db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
        SELECT max(coalesce(document.updated_at, document.published_at) COLLATE "C")
        FROM ingestion.administrative_document_observation AS document
        JOIN ingestion.observation AS proof ON proof.id = document.observation_id
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        WHERE batch.source = @source AND batch.publication_scope = @scope
        """, new { source, scope }, transaction, cancellationToken: token));

    internal static Task<bool> ScopeWithdrawnAsync(NpgsqlConnection db, NpgsqlTransaction? transaction,
        string source, string scope, CancellationToken token) => db.QuerySingleAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source AND external_id IN (@scope, @source || ':' || @scope))
        """, new { source, scope }, transaction, cancellationToken: token));

    internal static Task<bool> DocumentWithdrawnAsync(NpgsqlConnection db, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, CancellationToken token)
    {
        var document = snapshot.Document;
        return db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT ingestion.edition_is_withdrawn(@Source, @ExternalId, @Version, @Sha256, @Url, @WithdrawalAliases)
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256, document.Url, document.WithdrawalAliases },
            transaction, cancellationToken: token));
    }

    internal sealed record ProviderEdition(long Revision, string Sha256, string ExternalId, bool Withdrawn, bool Disputed);

    internal static Task<ProviderEdition?> LatestEditionAsync(NpgsqlConnection db, NpgsqlTransaction transaction,
        string source, string scope, CancellationToken token) => db.QuerySingleOrDefaultAsync<ProviderEdition>(new CommandDefinition("""
        SELECT batch.provider_revision AS "Revision", document.sha256 AS "Sha256", document.external_id AS "ExternalId",
            EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
            OR EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source AND scope = 'document'
                AND external_id IN (document.sha256,document.url)) AS "Withdrawn", EXISTS (
            SELECT FROM ingestion.open_review_conflict conflict
            WHERE (conflict.source, conflict.scope, conflict.provider_revision) = (@source, @scope, batch.provider_revision)
        ) AS "Disputed"
        FROM ingestion.batch AS batch JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE batch.source = @source AND batch.publication_scope = @scope AND batch.provider_revision IS NOT NULL
        ORDER BY batch.provider_revision DESC, batch.revision DESC LIMIT 1
        """, new { source, scope }, transaction, cancellationToken: token));

    internal static Task DisputeAsync(NpgsqlConnection db, NpgsqlTransaction transaction, string source,
        string scope, ProviderEdition prior, ObservationDocument incoming, CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
        INSERT INTO ingestion.review_edition_conflict(source, scope, provider_revision, first_sha256, second_sha256, original_key, incoming_key)
        VALUES (@source, @scope, @Revision, least(@before, @sha256), greatest(@before, @sha256), @original, @incoming)
        ON CONFLICT DO NOTHING
        """, new { source, scope, prior.Revision, before = prior.Sha256, incoming.Sha256, original = prior.ExternalId, incoming = incoming.ExternalId },
        transaction, cancellationToken: token));

    internal static Task BindNoticeAsync(NpgsqlConnection db, NpgsqlTransaction transaction, Guid batchId, OfficialNotice notice,
        long? providerRevision, CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
        INSERT INTO ingestion.review_notice (batch_id, source, person_key, url)
        VALUES (@batchId, @Source, @PersonKey, @Url);
        UPDATE ingestion.batch SET provider_revision = @providerRevision WHERE id = @batchId;
        """, new { batchId, notice.Source, notice.PersonKey, notice.Url, providerRevision }, transaction, cancellationToken: token));

    internal sealed record CurrentCapture(Guid BatchId, long Revision, string ExternalId, string Version, string Sha256,
        DateTime CollectedAt, long? ProviderRevision, bool Withdrawn);

    internal static Task<CurrentCapture?> ReadCurrentAsync(NpgsqlConnection db, NpgsqlTransaction? transaction,
        string source, string scope, CancellationToken token) => db.QuerySingleOrDefaultAsync<CurrentCapture>(new CommandDefinition("""
        SELECT batch.id AS "BatchId", batch.revision AS "Revision", document.external_id AS "ExternalId",
               split_part(document.version, ':capture:', 1) AS "Version", document.sha256 AS "Sha256",
               greatest(document.collected_at, batch.last_confirmed_at) AS "CollectedAt",
               batch.provider_revision AS "ProviderRevision",
               EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
               OR EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source AND scope = 'document'
                   AND external_id IN (@scope, document.url, document.sha256)) AS "Withdrawn"
        FROM ingestion.source_scope AS current
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) = (current.source, current.scope, current.revision)
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE (current.source, current.scope) = (@source, @scope)
        """, new { source, scope }, transaction, cancellationToken: token));

    internal static async Task<SnapshotResult> ConfirmAsync(NpgsqlConnection db, NpgsqlTransaction transaction, CurrentCapture previous,
        ObservationDocument incoming, CancellationToken token)
    {
        if (previous.Withdrawn)
            return new(null, previous.Revision, "withdrawn", 0);
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.batch SET last_confirmed_at = @CollectedAt
            WHERE id = @BatchId AND (last_confirmed_at IS NULL OR last_confirmed_at < @CollectedAt)
            """, new { previous.BatchId, incoming.CollectedAt }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return new(previous.BatchId, previous.Revision, "unchanged", 0);
    }
}
