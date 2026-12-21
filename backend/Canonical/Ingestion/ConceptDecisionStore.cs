using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record ConceptDecisionPair(ConceptDecisionDescription Left, ConceptDecisionDescription Right)
{
    public override string ToString() => nameof(ConceptDecisionPair);
}

internal sealed class ConceptDecisionStore(NpgsqlDataSource dataSource)
{
    public const string Kind = "concept-decisions";
    internal const string ContractVersion = "function-concept-predicate-v2";
    internal const string SchemaVersion = "1";

    internal static (ConceptDecisionPair Pair, string Key) Normalize(ConceptDecisionPair pair)
    {
        var left = Trim(pair.Left);
        var right = Trim(pair.Right);
        var order = StringComparer.Ordinal.Compare(left.Label, right.Label);
        if (order > 0 || order == 0 && StringComparer.Ordinal.Compare(left.Scope, right.Scope) > 0)
            (left, right) = (right, left);
        if (left == right || !ConceptJudgment.IsValid(left) || !ConceptJudgment.IsValid(right))
            throw new InvalidDataException("Deux descriptions professionnelles anonymes, distinctes et bornées sont requises.");

        var sorted = new ConceptDecisionPair(left, right);
        return (sorted, Key(sorted, ContractVersion, ConceptJudgment.PromptVersion));
    }

    internal static string Key(ConceptDecisionPair pair, string contract, string prompt) =>
        DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            ContractVersion = contract,
            PromptVersion = prompt,
            pair.Left,
            pair.Right
        }));

    internal async Task<string> QueueAsync(ConceptDecisionPair input, CancellationToken token)
    {
        var (pair, key) = Normalize(input);
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var archivedKey = Key(pair, ArchivedConceptJudgment.ContractVersion, ArchivedConceptJudgment.PromptVersion);
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM knowledge.concept_decision_question q
                WHERE q.reuse_key = @archivedKey AND q.contract_version = @ContractVersion AND q.prompt_version = @PromptVersion
                  AND (q.result_attempt_id IS NOT NULL OR EXISTS (
                      SELECT FROM knowledge.document_analysis_attempt a
                      WHERE a.origin_kind = @Kind AND a.origin_request_key = q.reuse_key
                        AND a.status IN ('submission_started', 'outcome_unknown', 'response_received'))))
            """, new { archivedKey, ArchivedConceptJudgment.ContractVersion, ArchivedConceptJudgment.PromptVersion, Kind },
            cancellationToken: token)))
            return archivedKey;

        await connection.ExecuteAsync(new CommandDefinition("""
            WITH registered AS (
                INSERT INTO knowledge.concept_decision_question
                    (reuse_key, contract_version, prompt_version, left_label, left_scope, right_label, right_scope)
                VALUES (@key, @ContractVersion, @PromptVersion, @LeftLabel, @LeftScope, @RightLabel, @RightScope)
                ON CONFLICT DO NOTHING
            )
            INSERT INTO knowledge.enrichment_request AS queued (kind, request_key, input_revision, priority)
            VALUES (@Kind, @key, 1, 0)
            ON CONFLICT (kind, request_key) DO UPDATE
            SET outcome = NULL, next_attempt_at = statement_timestamp(), attempts = 0
            WHERE queued.lease_token IS NULL AND queued.continuation IS NULL
              AND queued.outcome IN ('concept-authorization-pending', 'openai-access-pending', 'openai-access-rejected')
            """, new
        {
            key,
            ContractVersion,
            ConceptJudgment.PromptVersion,
            Kind,
            LeftLabel = pair.Left.Label,
            LeftScope = pair.Left.Scope,
            RightLabel = pair.Right.Label,
            RightScope = pair.Right.Scope
        }, cancellationToken: token));
        return key;
    }

    internal async Task<ConceptDecisionPair?> ReadAsync(string key, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var input = await connection.QuerySingleOrDefaultAsync<StoredPair>(new CommandDefinition("""
            SELECT left_label AS "LeftLabel", left_scope AS "LeftScope", right_label AS "RightLabel", right_scope AS "RightScope"
            FROM knowledge.concept_decision_question
            WHERE reuse_key = @key AND contract_version = @ContractVersion AND prompt_version = @PromptVersion
            """, new { key, ContractVersion, ConceptJudgment.PromptVersion }, cancellationToken: token));
        return input is null ? null : Restore(key, input.LeftLabel, input.LeftScope, input.RightLabel, input.RightScope);
    }

    internal static ConceptDecisionPair? Restore(string key, string leftLabel, string leftScope, string rightLabel, string rightScope)
    {
        try
        {
            var (pair, expectedKey) = Normalize(new(new(leftLabel, leftScope), new(rightLabel, rightScope)));
            return key == expectedKey ? pair : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal async Task<ArchivedConceptJudgment?> ReadArchiveAsync(string key, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<ArchivedConceptJudgment>(new CommandDefinition("""
            SELECT q.left_label AS "LeftLabel", q.left_scope AS "LeftScope", q.right_label AS "RightLabel",
                   q.right_scope AS "RightScope", a.request_json AS "Request", a.request_sha256 AS "RequestHash",
                   a.response_json AS "Response", q.probability AS "Probability", q.refused AS "Refused"
            FROM knowledge.concept_decision_question q
            JOIN knowledge.document_analysis_attempt a ON a.id = q.result_attempt_id AND a.reuse_key = q.reuse_key
            WHERE q.reuse_key = @key AND q.contract_version = @ContractVersion AND q.prompt_version = @PromptVersion
              AND a.origin_kind = @Kind AND a.origin_request_key = q.reuse_key AND a.status = 'response_received'
              AND (a.contract_version, a.prompt_version) = (q.contract_version, q.prompt_version)
              AND a.model = @Model AND a.schema_version = @SchemaVersion AND a.payload_redacted_at IS NULL
              AND a.request_json IS NOT NULL AND a.response_json IS NOT NULL
            """, new
        {
            key,
            ArchivedConceptJudgment.ContractVersion,
            ArchivedConceptJudgment.PromptVersion,
            Kind,
            LunaResponses.Model,
            SchemaVersion
        }, cancellationToken: token));
    }

    internal async Task<bool> RecoverAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            WITH expired AS MATERIALIZED (
                SELECT request.request_key, request.continuation
                FROM knowledge.enrichment_request request
                JOIN knowledge.document_analysis_attempt a ON a.id::text = request.continuation
                WHERE request.kind = @Kind AND (request.lease_expires_at IS NULL OR request.lease_expires_at <= clock_timestamp())
                  AND a.status = 'submission_started' AND a.batch_project_id IS NULL AND a.origin_kind = @Kind
                  AND a.origin_request_key = request.request_key
                FOR UPDATE OF request SKIP LOCKED
            ), unknown AS (
                UPDATE knowledge.document_analysis_attempt a
                SET status = 'outcome_unknown', updated_at = clock_timestamp()
                FROM expired WHERE a.id::text = expired.continuation AND a.status = 'submission_started'
                RETURNING a.id
            )
            UPDATE knowledge.enrichment_request request
            SET outcome = 'openai-outcome-unknown', lease_token = NULL, lease_expires_at = NULL
            FROM unknown WHERE request.kind = @Kind AND request.continuation = unknown.id::text
            """, new { Kind }, cancellationToken: token));
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.enrichment_request request
                JOIN knowledge.document_analysis_attempt a ON a.id::text = request.continuation
                WHERE request.kind = @Kind AND a.origin_kind = @Kind AND a.status = 'outcome_unknown')
            """, new { Kind }, cancellationToken: token));
    }

    internal async Task<bool> IsWaitingAsync(string destination, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.document_analysis_remote_batch
                WHERE project_id = @destination AND phase <> 'done')
                OR EXISTS (SELECT FROM knowledge.document_analysis_attempt
                  WHERE origin_kind = @Kind AND status = 'submission_started')
            """, new { destination, Kind }, cancellationToken: token));
    }

    internal async Task<string> FinishAsync(EnrichmentClaim claim, Guid id, string outcome, ConceptDecisionResult? answer,
        string? body, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await EnrichmentQueue.FinishAsync(connection, transaction, claim, outcome, null, false, token))
            return "superseded";

        if (answer is not null)
        {
            var changed = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.concept_decision_question AS question
                SET result_attempt_id = @id, probability = @Probability, refused = @Refused
                FROM knowledge.document_analysis_attempt AS attempt
                WHERE attempt.id = @id AND question.reuse_key = @RequestKey AND attempt.reuse_key = question.reuse_key
                  AND attempt.origin_kind = @Kind AND attempt.status = 'response_received' AND attempt.response_json = @body
                  AND (question.result_attempt_id IS NULL OR question.result_attempt_id = attempt.id)
                """, new { id, claim.RequestKey, Kind, answer.Probability, answer.Refused, body }, transaction, cancellationToken: token));
            if (changed != 1)
                return "superseded";
        }

        await transaction.CommitAsync(token);
        return outcome;
    }

    private static ConceptDecisionDescription Trim(ConceptDecisionDescription? description) =>
        description?.Label is { } label && description.Scope is { } scope
            ? new(label.Trim(), scope.Trim())
            : throw new InvalidDataException("Les deux descriptions anonymes sont requises.");

    private sealed record StoredPair(string LeftLabel, string LeftScope, string RightLabel, string RightScope);
}
