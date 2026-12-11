using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ExactIdentityResolution
{
    public static Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, CancellationToken token) => RefreshAsync(connection, transaction, source, scope, null, token);

    public static Task RefreshWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, string key, CancellationToken token) =>
        RefreshAsync(connection, transaction, source, null, new Withdrawal(scope, key), token);

    public static async Task RecheckRegisteredRulesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        var rules = await connection.QueryAsync<Rule>(new CommandDefinition("""
            WITH pending AS (
                DELETE FROM knowledge.exact_identity_rule_recheck RETURNING method, rule_version
            )
            SELECT method AS Method, rule_version AS Version
            FROM pending
            ORDER BY Method, Version
            """, transaction: transaction, cancellationToken: token));
        foreach (var rule in rules)
            await RefreshAsync(connection, transaction, rule, references: null, waitForProjection: true, token);
    }

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string? scope, Withdrawal? withdrawal, CancellationToken token)
    {
        var rules = (await connection.QueryAsync<Rule>(new CommandDefinition("""
            SELECT method AS Method, rule_version AS Version
            FROM knowledge.exact_identity_adapter
            WHERE source = @source AND (@scope::text IS NULL OR scope_is_reference = (@scope::text <> ''))
            ORDER BY Method, Version
            """, new { source, scope }, transaction, cancellationToken: token))).AsList();
        if (rules.Count == 0)
            return;

        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
            cancellationToken: token));
        foreach (var rule in rules)
        {
            string[]? references = scope is { Length: > 0 } ? [scope] : null;
            if (withdrawal is not null)
            {
                references = (await connection.QueryAsync<string>(new CommandDefinition("""
                    SELECT reference_id
                    FROM knowledge.exact_identity_withdrawal_references(@Method, @Version, @source, @Scope, @Key)
                    """, new { rule.Method, rule.Version, source, withdrawal.Scope, withdrawal.Key },
                    transaction, cancellationToken: token))).ToArray();
            }
            await RefreshAsync(connection, transaction, rule, references, waitForProjection: withdrawal is null, token);
        }
    }

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Rule rule,
        string[]? references, bool waitForProjection, CancellationToken token)
    {
        if (references is { Length: 0 })
            return;

        var inputs = (await connection.QueryAsync<ResolutionInput>(new CommandDefinition(ReadInputs,
            new { rule.Method, rule.Version, references, waitForProjection }, transaction, cancellationToken: token))).AsList();
        var evidence = inputs.Where(input => input.Evaluated).Select(input => new EvaluatedIdentityCandidate(
            input.ClaimantId, input.SubjectId, input.ClaimObservationId, input.DecisionObservationId,
            input.ReferenceId, null)).ToArray();
        var affected = inputs.Select(input => input.ClaimantId).Distinct().ToArray();
        await IdentityResolution.RefreshAsync(connection, transaction, rule.Method, rule.Version, affected, evidence, token);
    }

    // Read readiness and evidence in the same snapshot. A catalogue publication revisits the rule,
    // while a scoped publication revisits its reference. Explicit withdrawals are applied immediately.
    private const string ReadInputs = """
        WITH adapters AS MATERIALIZED (
            SELECT source, scope_is_reference
            FROM knowledge.exact_identity_adapter
            WHERE (method, rule_version) = (@Method, @Version) AND @waitForProjection
        ), ready_catalogues AS MATERIALIZED (
            SELECT 1 WHERE NOT EXISTS (
                SELECT FROM adapters AS adapter
                LEFT JOIN knowledge.source_projection AS projected USING (source)
                JOIN ingestion.batch AS accepted ON accepted.source = adapter.source AND accepted.publication_scope = ''
                    AND accepted.revision > coalesce(projected.revision, 0)
                WHERE NOT adapter.scope_is_reference
            )
        ), inputs AS MATERIALIZED (
            SELECT proof.*, true AS evaluated
            FROM ready_catalogues
            CROSS JOIN LATERAL knowledge.exact_identity_candidates(@Method, @Version, @references) AS proof
            UNION ALL
            SELECT candidate.claimant_id, candidate.subject_id, candidate.claim_observation_id,
                   candidate.decision_observation_id, candidate.reference_id, false AS evaluated
            FROM ready_catalogues
            CROSS JOIN knowledge.identity_candidate AS candidate
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
              AND (@references::text[] IS NULL OR candidate.reference_id = ANY(@references))
        ), pending_references AS MATERIALIZED (
            SELECT DISTINCT accepted.scope
            FROM (SELECT DISTINCT reference_id FROM inputs) AS requested
            JOIN ingestion.source_scope AS accepted ON accepted.scope = requested.reference_id
            JOIN adapters AS adapter ON adapter.source = accepted.source AND adapter.scope_is_reference
            LEFT JOIN knowledge.scope_projection AS projected
                ON (projected.source, projected.scope) = (accepted.source, accepted.scope)
            WHERE accepted.revision > coalesce(projected.revision, 0)
        )
        SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
               decision_observation_id AS DecisionObservationId, reference_id AS ReferenceId, evaluated
        FROM inputs
        WHERE NOT EXISTS (SELECT FROM pending_references WHERE scope = inputs.reference_id)
        """;

    private sealed record ResolutionInput(Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
        string ReferenceId, bool Evaluated);
    private sealed record Rule(string Method, int Version);
    private sealed record Withdrawal(string Scope, string Key);
}
