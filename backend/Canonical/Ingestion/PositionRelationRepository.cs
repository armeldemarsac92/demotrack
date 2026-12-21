using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionRelationDecision(long DocumentId, long? PreviousId, int? Candidate, int? Proposal,
    Guid? FirstAttempt, Guid? SecondAttempt, string? Verdict, string? Reason, string[] ChangedFields);

internal static class PositionRelationRepository
{
    // A changed reading or a withdrawal can resolve a pending decision even
    // if the input bytes and manual exceptions have not changed.
    internal static async Task<string> PublicationFingerprintAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] members,
        string configurationFingerprint, CancellationToken token)
    {
        var inputs = await db.ExecuteScalarAsync<string>(new CommandDefinition("""
            WITH dependencies AS (
                SELECT DISTINCT previous_id AS id FROM knowledge.position_relation
                WHERE document_id = ANY(@members) AND reason IS NOT NULL AND previous_id IS NOT NULL
            ), evidence AS (
                SELECT 'p' || id AS key, EXISTS (SELECT FROM ingestion.public_observation o WHERE o.id = d.id OFFSET 0)::text AS value
                FROM dependencies d
                UNION
                SELECT 'a' || a.id, encode(sha256(convert_to(a.anchored_facts::text, 'UTF8')), 'hex')
                FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                WHERE b.input_document_id = ANY(@members) AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
                  AND a.contract_version = 'position-relations-v1' AND a.status = 'response_received'
            )
            SELECT string_agg(key || value, ',' ORDER BY key) FROM evidence
            """, new { members }, tx, cancellationToken: token));
        // Re-evaluate captures closed under the previous omission policy on
        // their next collection. The keys of the underlying readings are unchanged.
        return inputs is null ? configurationFingerprint
            : DocumentExtraction.Digest("relation-coverage-v2:" + configurationFingerprint + ":" + inputs);
    }

    internal static async Task<int[]> PendingCandidatesAsync(NpgsqlDataSource dataSource, long documentId, Guid first,
        Guid second, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        return (await db.QueryAsync<int>(new CommandDefinition("""
            SELECT DISTINCT candidate FROM knowledge.position_relation
                WHERE document_id = @documentId AND first_attempt = @first AND second_attempt = @second
                  AND reason = 'candidate-omitted' AND candidate IS NOT NULL
            """, new { documentId, first, second }, cancellationToken: token))).ToArray();
    }

    internal static async Task<bool> RecordMissingAsync(NpgsqlConnection db, NpgsqlTransaction tx, long documentId,
        PriorPosition[] history, int offset, PositionRelationAssessment[] assessments,
        Guid? first, Guid? second, CancellationToken token)
    {
        var omitted = PositionAdmission.Omitted(history, offset, assessments).ToArray();
        foreach (var missing in omitted)
            await RecordAsync(db, tx, new(documentId, missing.ObservationId, offset + Array.IndexOf(history, missing) + 1,
                null, first, second, null, "candidate-omitted", []), token);
        return omitted.Length != 0;
    }

    internal static Task<bool> AnswersAvailableAsync(NpgsqlConnection db, NpgsqlTransaction tx, long documentId, Guid? readingAttempt,
        Guid? reviewAttempt, CancellationToken token, PositionRelationAssessment[]? assessments = null)
    {
        if (readingAttempt is null || reviewAttempt is null || readingAttempt == reviewAttempt)
            return Task.FromResult(false);
        var attempts = (assessments ?? []).SelectMany(a => new[] { a.FirstSupplement, a.SecondSupplement })
            .OfType<Guid>().Append(readingAttempt.Value).Append(reviewAttempt.Value).Distinct().ToArray();
        return db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT count(DISTINCT b.attempt_id) = cardinality(@attempts) FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
            WHERE d.id = @DocumentId AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
              AND a.status = 'response_received' AND b.attempt_id = ANY(@attempts)
            """, new { documentId, attempts }, tx, cancellationToken: token));
    }

    internal static Task<long> RecordAsync(NpgsqlConnection db, NpgsqlTransaction tx, PositionRelationDecision decision,
        CancellationToken token)
    {
        var parameters = new DynamicParameters(decision);
        parameters.Add("fingerprint", DocumentExtraction.Digest(System.Text.Json.JsonSerializer.Serialize(decision)));
        return db.QuerySingleAsync<long>(new CommandDefinition("""
            WITH added AS (
                INSERT INTO knowledge.position_relation(document_id, previous_id, candidate, proposal,
                    first_attempt, second_attempt, verdict, reason, changed_fields, fingerprint)
                VALUES (@DocumentId, @PreviousId, @Candidate, @Proposal, @FirstAttempt, @SecondAttempt, @Verdict, @Reason,
                    @ChangedFields, @fingerprint)
                ON CONFLICT (fingerprint) DO NOTHING
                RETURNING id
            )
            SELECT id FROM added UNION ALL SELECT id FROM knowledge.position_relation WHERE fingerprint = @fingerprint
            """, parameters, tx, cancellationToken: token));
    }

    internal static Task SetSuspendedAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] replacements, bool suspended,
        CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.position_revision
            SET suspended_at = CASE WHEN @suspended THEN statement_timestamp() END
            WHERE observation_id = ANY(@replacements) AND (suspended_at IS NULL) = @suspended
            """, new { replacements, suspended }, tx, cancellationToken: token));

    internal static Task LinkAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid accepted, string replacement,
        long relationId, CancellationToken token, bool independent = false) =>
        db.ExecuteAsync(new CommandDefinition("""
            WITH reissued AS (
                DELETE FROM ingestion.position_revision
                WHERE relation_id = @relationId AND suspended_at IS NOT NULL
                RETURNING observation_id, relation_id
            ), retained AS (
                INSERT INTO knowledge.position_revision_history(observation_id,relation_id)
                SELECT observation_id, relation_id FROM reissued
            ), linked AS (
                INSERT INTO ingestion.position_revision (observation_id, relation_id)
                SELECT o.id, @relationId FROM ingestion.observation o
                WHERE o.batch_id = @accepted AND o.kind = 'position' AND o.external_id = @replacement
                RETURNING observation_id
            )
            INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
            SELECT linked.observation_id, 'document', keys.key, false
            FROM linked JOIN knowledge.position_relation r ON r.id = @relationId
            JOIN ingestion.observation_document l ON l.observation_id = r.previous_id
            JOIN ingestion.document d ON d.id = l.document_id
            CROSS JOIN LATERAL (
                SELECT unnest(d.withdrawal_keys || ARRAY[d.sha256, d.url]) AS key
                UNION SELECT k.external_id FROM ingestion.observation_withdrawal_key k
                      WHERE k.observation_id = r.previous_id AND k.scope = 'document'
            ) keys
            WHERE NOT @independent AND nullif(keys.key, '') IS NOT NULL ON CONFLICT DO NOTHING
            """, new { accepted, replacement, relationId, independent }, tx, cancellationToken: token));
}
