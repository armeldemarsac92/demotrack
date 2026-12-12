using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record ConceptDecisionPair(ConceptDecisionDescription Left, ConceptDecisionDescription Right);

internal sealed class ConceptDecisionStore(NpgsqlDataSource dataSource)
{
    public const string Kind = "concept-decisions";
    private const string ContractVersion = "function-concept-predicate-v1";

    public async Task<string> QueueAsync(ConceptDecisionPair pair, CancellationToken token)
    {
        var left = Trim(pair.Left);
        var right = Trim(pair.Right);
        if (Compare(left, right) > 0)
            (left, right) = (right, left);
        if (left == right || ConceptDecisionsClient.Prepare(left, right) is null)
            throw new InvalidDataException("La paire de concepts doit distinguer deux libellés contextualisés et respecter la taille autorisée.");

        var key = Digest(JsonSerializer.Serialize(new
        {
            ContractVersion, ConceptDecisionsClient.PromptVersion, Left = left, Right = right
        }));
        await using var connection = await dataSource.OpenConnectionAsync(token);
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
            WHERE queued.lease_token IS NULL AND queued.outcome = 'openai-access-rejected'
            """, new
        {
            key, ContractVersion, ConceptDecisionsClient.PromptVersion, Kind, LeftLabel = left.Label, LeftScope = left.Scope,
            RightLabel = right.Label, RightScope = right.Scope
        }, cancellationToken: token));
        return key;
    }

    public async Task<DocumentAnalysisStart> BeginAsync(EnrichmentClaim claim, bool maySubmit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        var input = await connection.QuerySingleOrDefaultAsync<StoredPair>(new CommandDefinition("""
            SELECT contract_version AS "ContractVersion", prompt_version AS "PromptVersion",
                   left_label AS "LeftLabel", left_scope AS "LeftScope", right_label AS "RightLabel", right_scope AS "RightScope"
            FROM knowledge.concept_decision_question WHERE reuse_key = @RequestKey
            """, claim, transaction, cancellationToken: token));
        if (input is null)
            return new(DocumentAnalysisStartKind.Superseded);

        var existing = await connection.QuerySingleOrDefaultAsync<StoredAttempt>(new CommandDefinition("""
            SELECT id, status, request_json AS "RequestJson", response_json AS "ResponseJson",
                   validation_outcome AS "FailureOutcome"
            FROM knowledge.document_analysis_attempt
            WHERE reuse_key = @RequestKey AND origin_kind = @Kind AND origin_request_key = @RequestKey
              AND status IN ('submission_started', 'response_received', 'outcome_unknown', 'permanent_failure')
            FOR UPDATE
            """, claim, transaction, cancellationToken: token));
        if (existing is not null)
        {
            var start = existing.Status is "response_received" or "permanent_failure"
                ? DocumentAnalysisStartKind.Reuse : DocumentAnalysisStartKind.Unknown;
            return new(start, new(existing.Id, existing.RequestJson, existing.ResponseJson, existing.FailureOutcome, input.ContractVersion));
        }
        if (claim.ResumeResponse || input.ContractVersion != ContractVersion || input.PromptVersion != ConceptDecisionsClient.PromptVersion)
            return new(DocumentAnalysisStartKind.RecoveryInputChanged);
        if (!maySubmit)
            return new(DocumentAnalysisStartKind.NoProviderAccess);

        var request = ConceptDecisionsClient.Prepare(new(input.LeftLabel, input.LeftScope), new(input.RightLabel, input.RightScope));
        if (request is null)
            return new(DocumentAnalysisStartKind.InputTooLarge);
        if (request.MaximumCostUsd > OpenAiBudget.DailyLimitUsd)
            return new(DocumentAnalysisStartKind.TooExpensive);
        var (budgetDay, reservedAt, reserved) = await OpenAiBudget.ReserveAsync(connection, transaction, request.MaximumCostUsd, token);
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);
        if (!reserved)
        {
            await OpenAiBudget.DeferAsync(connection, transaction, claim, budgetDay, request.MaximumCostUsd, claim.RequestKey, token);
            await transaction.CommitAsync(token);
            return new(DocumentAnalysisStartKind.BudgetDeferred);
        }

        var id = Guid.NewGuid();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.document_analysis_attempt (id, reuse_key, model, contract_version, prompt_version,
                schema_version, pricing_version, request_sha256, request_json, origin_kind, origin_request_key,
                origin_lease_token, budget_day, reserved_cost_usd, status, submitted_at)
            VALUES (@id, @RequestKey, @Model, @ContractVersion, @PromptVersion, '1', @PricingVersion, @sha256,
                @Json, @Kind, @RequestKey, @LeaseToken, @budgetDay::date, @MaximumCostUsd, 'submission_started', @reservedAt);

            UPDATE knowledge.enrichment_request SET continuation = @id::text
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new
        {
            id, claim.Kind, claim.RequestKey, claim.LeaseToken, input.ContractVersion, input.PromptVersion,
            ConceptDecisionsClient.Model, request.PricingVersion, sha256 = Digest(request.Json), request.Json,
            budgetDay, reservedAt, request.MaximumCostUsd
        }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return new(DocumentAnalysisStartKind.Submit, new(id, request.Json, null, null, input.ContractVersion));
    }

    public async Task RecordResponseAsync(Guid attemptId, string json, string? remoteId, string? usageJson,
        decimal? costUsd, ConceptDecisionResult? result, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await OpenAiBudget.RecordResponseAsync(connection, transaction, attemptId, json, remoteId, usageJson, costUsd, token);
        if (result is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.concept_decision_question AS question
                SET result_attempt_id = @attemptId, probability = @Probability, refused = @Refused
                FROM knowledge.document_analysis_attempt AS attempt
                WHERE attempt.id = @attemptId AND attempt.reuse_key = question.reuse_key AND attempt.origin_kind = @Kind
                  AND attempt.status = 'response_received' AND attempt.response_json = @json
                """, new { attemptId, result.Probability, result.Refused, Kind, json }, transaction, cancellationToken: token));
        }
        await transaction.CommitAsync(token);
    }

    private static ConceptDecisionDescription Trim(ConceptDecisionDescription? description) =>
        description?.Label is { } label && description.Scope is { } scope
            ? new(label.Trim(), scope.Trim())
            : throw new InvalidDataException("Les deux descriptions anonymes sont requises.");

    private static int Compare(ConceptDecisionDescription left, ConceptDecisionDescription right)
    {
        var labelOrder = StringComparer.Ordinal.Compare(left.Label, right.Label);
        return labelOrder != 0 ? labelOrder : StringComparer.Ordinal.Compare(left.Scope, right.Scope);
    }

    private static string Digest(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private sealed record StoredPair(string ContractVersion, string PromptVersion, string LeftLabel, string LeftScope,
        string RightLabel, string RightScope);
    private sealed record StoredAttempt(Guid Id, string Status, string RequestJson, string? ResponseJson, string? FailureOutcome);
}
