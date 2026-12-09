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
            await RefreshAsync(connection, transaction, rule, references: null, token);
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
            await RefreshAsync(connection, transaction, rule, references, token);
        }
    }

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Rule rule,
        string[]? references, CancellationToken token)
    {
        if (references is { Length: 0 })
            return;

        var parameters = new { rule.Method, rule.Version, references };
        var evidence = (await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
                   NULL::bigint AS ContradictionObservationId
            FROM knowledge.exact_identity_candidates(@Method, @Version, @references)
            """, parameters, transaction, cancellationToken: token))).AsList();
        var previous = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT claimant_id FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
              AND (@references::text[] IS NULL OR reference_id = ANY(@references))
            """, parameters, transaction, cancellationToken: token));
        var affected = evidence.Select(proof => proof.ClaimantId).Union(previous).ToArray();
        await IdentityResolution.RefreshAsync(connection, transaction, rule.Method, rule.Version, affected, evidence, token);
    }

    private sealed record Rule(string Method, int Version);
    private sealed record Withdrawal(string Scope, string Key);
}
