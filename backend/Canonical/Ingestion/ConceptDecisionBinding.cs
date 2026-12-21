using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// A vocabulary question has no public document or person to attach to a reading.
// The attempt and its authorization are recorded in the same reservation.
internal sealed record ConceptDecisionBinding(string Reference, OpenAiRequest Request) : IAnalysisBinding
{
    public override string ToString() => nameof(ConceptDecisionBinding);

    public Task<bool> IsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        CancellationToken token) => connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT true FROM knowledge.concept_decision_question
            WHERE reuse_key = @RequestKey AND contract_version = @ContractVersion AND prompt_version = @PromptVersion
            FOR SHARE
            """, new { claim.RequestKey, ConceptDecisionStore.ContractVersion, ConceptJudgment.PromptVersion },
            transaction, cancellationToken: token));

    public Task<bool> BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        Guid attemptId, CancellationToken token) => connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            WITH compatible AS (
                SELECT id, origin_lease_token FROM knowledge.document_analysis_attempt
                WHERE id = @attemptId AND reuse_key = @RequestKey AND (origin_kind, origin_request_key) = (@Kind, @RequestKey)
                  AND (model, contract_version, prompt_version, schema_version) = (@Model, @ContractVersion, @PromptVersion, @SchemaVersion)
                  AND request_json = @Json AND payload_redacted_at IS NULL AND batch_project_id = @BatchDestination
            ), registered AS (
                INSERT INTO knowledge.analysis_question_authorization(attempt_id, destination, reference)
                SELECT id, @BatchDestination, @Reference FROM compatible WHERE origin_lease_token = @LeaseToken
                ON CONFLICT DO NOTHING RETURNING attempt_id
            )
            SELECT EXISTS (SELECT FROM registered) OR EXISTS (
                SELECT FROM compatible c JOIN knowledge.analysis_question_authorization p ON p.attempt_id = c.id
                WHERE p.destination = @BatchDestination AND p.reference = @Reference)
            """, new
        {
            attemptId,
            claim.Kind,
            claim.RequestKey,
            claim.LeaseToken,
            LunaResponses.Model,
            ConceptDecisionStore.ContractVersion,
            ConceptJudgment.PromptVersion,
            ConceptDecisionStore.SchemaVersion,
            Request.Json,
            Request.BatchDestination,
            Reference
        }, transaction, cancellationToken: token));

    internal static async Task<HashSet<Guid>> AllowedAsync(NpgsqlConnection db, Guid[] ids, LunaResponses client,
        Func<string, string?> uploadPermission, CancellationToken token)
    {
        var attempts = await db.QueryAsync<Pending>(new CommandDefinition("""
            SELECT a.id, a.reuse_key AS "Key", p.reference, a.request_json AS "Body",
                   c.left_label AS "LeftLabel", c.left_scope AS "LeftScope", c.right_label AS "RightLabel", c.right_scope AS "RightScope"
            FROM knowledge.document_analysis_attempt a
            JOIN knowledge.analysis_question_authorization p ON p.attempt_id = a.id AND p.destination = a.batch_project_id
            JOIN knowledge.concept_decision_question c ON c.reuse_key = a.reuse_key
            JOIN knowledge.enrichment_request q ON (q.kind, q.request_key) = (a.origin_kind, a.origin_request_key)
                AND q.continuation = a.id::text
            WHERE a.id = ANY(@ids) AND a.origin_kind = @Kind AND a.origin_request_key = c.reuse_key
              AND a.model = @Model AND a.schema_version = @SchemaVersion AND a.batch_project_id = @Destination
              AND (c.contract_version, c.prompt_version) = (@ContractVersion, @PromptVersion)
              AND (a.contract_version, a.prompt_version) = (c.contract_version, c.prompt_version)
              AND a.payload_redacted_at IS NULL AND a.request_json IS NOT NULL
            """, new
        {
            ids,
            ConceptDecisionStore.Kind,
            LunaResponses.Model,
            ConceptDecisionStore.ContractVersion,
            ConceptJudgment.PromptVersion,
            ConceptDecisionStore.SchemaVersion,
            client.Destination
        }, cancellationToken: token));

        var allowed = new HashSet<Guid>();
        foreach (var row in attempts)
        {
            if (uploadPermission(row.Key) != row.Reference)
                continue;
            var pair = ConceptDecisionStore.Restore(row.Key, row.LeftLabel, row.LeftScope, row.RightLabel, row.RightScope);
            if (pair is not null && ConceptJudgment.Prepare(client, pair).Json == row.Body)
                allowed.Add(row.Id);
        }
        return allowed;
    }

    private sealed record Pending(Guid Id, string Key, string Reference, string Body,
        string LeftLabel, string LeftScope, string RightLabel, string RightScope);
}
