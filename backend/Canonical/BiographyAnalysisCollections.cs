using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record BiographyAnalysisReady(string RequestKey, long InputId, long Generation,
    Guid AttemptId, string Response, string Input, string ReuseKey);

internal sealed record BiographyAnalysisChild(string? Input, string Url, string Sha256, bool Published);
internal sealed record BiographyAnalysisParent(string? Input, DateTime CollectedAt, string Sha256);

internal static class BiographyAnalysisCollections
{
    internal static Task<long?> RecordCaptureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, DateTimeOffset collectedAt, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("""
            UPDATE ingestion.source SET last_biography_capture_at = @collectedAt
            WHERE key = @source AND (last_biography_capture_at IS NULL OR last_biography_capture_at <= @collectedAt)
            RETURNING revision
            """, new { source, collectedAt }, transaction, cancellationToken: token));

    internal static Task<Guid?> FindPublishedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string collectionKey, string collectionVersion, long revision, string edition,
        CancellationToken token, DateOnly? dueOn = null) =>
        connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT batch.id
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS published ON published.id = batch.document_id
            JOIN ingestion.document AS captured
              ON (captured.source, captured.external_id, captured.version, captured.sha256) =
                 (@source, @collectionKey, 'analysis-input:' || @collectionVersion, published.sha256)
            WHERE (batch.source, batch.revision) = (@source, @revision)
              AND starts_with(published.version, @collectionVersion || ':capture:')
              AND captured.analysis_input->>'Edition' = @edition
              AND (@dueOn::date IS NULL OR NOT EXISTS (
                  SELECT FROM ingestion.position_observation AS role
                  JOIN ingestion.observation AS proof ON proof.id = role.observation_id
                  WHERE role.batch_id = batch.id AND proof.visibility = 'restricted'
                    AND role.effective_from_precision = 'day' AND role.effective_from <= @dueOn
              ))
            """, new { source, collectionKey, collectionVersion, revision, edition, dueOn }, transaction, cancellationToken: token));

    internal static Task<long> StageParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, ObservationDocument document, CancellationToken token) =>
        connection.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.document AS captured
                (source, external_id, version, producer, title, url, license, collected_at, sha256)
            VALUES (@source, @ExternalId, 'analysis-input:' || @Version, @Producer, @Title, @Url, @License, @CollectedAt, @Sha256)
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = captured.sha256
            RETURNING id
            """, new { source, document.ExternalId, document.Version, document.Producer, document.Title,
                document.Url, document.License, document.CollectedAt, document.Sha256 }, transaction, cancellationToken: token));

    internal static Task WriteMembersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long parent,
        string payload, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.document SET analysis_input = @payload::jsonb WHERE id = @parent AND analysis_input IS NULL
            """, new { parent, payload }, transaction, cancellationToken: token));

    // A newer capture supersedes pending requests even if it is ineligible for transfer.
    internal static Task InvalidateOlderRequestsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string captureChanged, DateTimeOffset collectedAt, string[] keep, Guid? batchId, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request AS request
            SET documentary_generation = request.documentary_generation + 1,
                outcome = @captureChanged, next_attempt_at = NULL,
                continuation = NULL, lease_token = NULL, lease_expires_at = NULL,
                analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
            FROM ingestion.document AS captured
            WHERE request.kind = @source AND (captured.source, captured.id) = (request.kind, request.input_revision)
              AND NOT (request.request_key = ANY (@keep))
              AND captured.collected_at <= @collectedAt
              AND request.outcome IS DISTINCT FROM 'documented'
              AND request.outcome IS DISTINCT FROM @captureChanged
              AND NOT EXISTS (
                  SELECT FROM knowledge.document_analysis_binding AS admitted
                  WHERE admitted.admitted_batch_id = @batchId AND
                      (admitted.kind, admitted.request_key, admitted.input_document_id, admitted.documentary_generation) =
                      (request.kind, request.request_key, request.input_revision, request.documentary_generation)
              )
            """, new { source, captureChanged, collectedAt, batchId, keep }, transaction, cancellationToken: token));

    internal static Task<BiographyAnalysisChild?> ReadChildAsync(NpgsqlConnection connection, EnrichmentClaim claim,
        string inputVersion, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<BiographyAnalysisChild>(new CommandDefinition("""
            SELECT document.analysis_input::text AS Input, document.url, document.sha256,
                   EXISTS (
                       SELECT FROM knowledge.document_analysis_binding AS binding
                       JOIN ingestion.batch AS admitted ON admitted.id = binding.admitted_batch_id
                       JOIN ingestion.source AS active ON (active.key, active.revision) = (admitted.source, admitted.revision)
                       WHERE binding.input_document_id = document.id AND binding.withdrawn_at IS NULL
                   ) AS Published
            FROM ingestion.document AS document
            WHERE (document.id, document.source, document.external_id, document.version) =
                (@InputRevision, @Kind, @RequestKey, @inputVersion)
            """, new { claim.InputRevision, claim.Kind, claim.RequestKey, inputVersion }, cancellationToken: token));

    internal static Task<BiographyAnalysisParent?> ReadParentAsync(NpgsqlConnection connection, string source,
        string collectionKey, string inputVersion, long parent, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<BiographyAnalysisParent>(new CommandDefinition("""
            SELECT analysis_input::text AS Input, collected_at AS CollectedAt, sha256
            FROM ingestion.document
            WHERE (id, source, external_id, version) = (@parent, @source, @collectionKey, @inputVersion)
            """, new { parent, source, collectionKey, inputVersion }, cancellationToken: token));

    internal static async Task<string[]> ReadMembersAsync(NpgsqlConnection connection, string source, string inputVersion,
        string[] requestKeys, long[] inputIds, CancellationToken token) =>
        (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT child.analysis_input::text
            FROM unnest(@requestKeys::text[], @inputIds::bigint[]) AS member(request_key, input_id)
            JOIN ingestion.document AS child ON
              (child.source, child.external_id, child.id, child.version) = (@source, member.request_key, member.input_id, @inputVersion)
            WHERE child.analysis_input IS NOT NULL
            """, new { source, inputVersion, requestKeys, inputIds }, cancellationToken: token))).ToArray();

    internal static async Task<BiographyAnalysisReady[]?> ReadyNoticesAsync(NpgsqlDataSource dataSource, string source,
        string[] requestKeys, long[] inputIds, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var ready = (await connection.QueryAsync<BiographyAnalysisReady>(new CommandDefinition("""
            SELECT request.request_key AS RequestKey, captured.id AS InputId, request.documentary_generation AS Generation,
                   attempt.id AS AttemptId, attempt.response_json AS Response, captured.analysis_input::text AS Input,
                   attempt.reuse_key AS ReuseKey
            FROM unnest(@requestKeys::text[], @inputIds::bigint[]) AS member(request_key, input_id)
            JOIN knowledge.enrichment_request AS request
              ON (request.kind, request.request_key, request.input_revision) = (@source, member.request_key, member.input_id)
            JOIN ingestion.document AS captured ON captured.id = request.input_revision
            JOIN knowledge.document_analysis_binding AS binding ON
                (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                (request.kind, request.request_key, request.input_revision, request.documentary_generation)
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            WHERE captured.analysis_input IS NOT NULL AND binding.withdrawn_at IS NULL
              AND attempt.status = 'response_received' AND attempt.payload_redacted_at IS NULL AND attempt.response_json IS NOT NULL
            """, new { source, requestKeys, inputIds }, cancellationToken: token))).ToArray();
        return ready.Length == requestKeys.Length && ready.Select(row => row.InputId).Distinct().Count() == ready.Length
            ? ready : null;
    }
}
