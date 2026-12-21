using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record IdentityDecision(Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
    string ReferenceId, string State, string? CompetitionScope = null);

// Update the decisions for the affected evidence only. A repeated delivery
// leaves both the stored decisions and their transition journal unchanged.
internal sealed class IdentityDecisionRepository(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    private static readonly JsonSerializerOptions Fields = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal async Task<IdentityDirections> AnchorsAsync(Guid[] ids, CancellationToken token)
    {
        async Task<HashSet<(Guid Root, Guid Alias)>> ReadAsync(Guid[] witnesses) => witnesses.Length == 0 ? [] :
            (await connection.QueryAsync<(Guid, Guid)>(new CommandDefinition("""
                SELECT canonical_id, alias_id FROM read_model.independent_person_anchor
                WHERE canonical_id = ANY(@witnesses) OR alias_id = ANY(@witnesses)
                """, new { witnesses }, transaction, cancellationToken: token))).ToHashSet();

        var anchors = await ReadAsync(ids);
        var additionalRoots = anchors.Select(pair => pair.Root).Except(ids).ToArray();
        if (additionalRoots.Length > 0)
            anchors.UnionWith(await ReadAsync(additionalRoots));
        return new IdentityDirections(anchors);
    }

    internal async Task SaveAsync(string method, long[] affected, IEnumerable<IdentityDecision> current, string operation,
        CancellationToken token, bool rebuilding = false)
    {
        // The caller has acquired the dependency locks for this evidence.
        var evaluated = current.ToArray();
        var previous = (await connection.QueryAsync<IdentityDecision>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
                   state, competition_scope AS CompetitionScope
            FROM knowledge.identity_candidate WHERE method = @method AND rule_version = 1
              AND (claim_observation_id = ANY(@affected) OR decision_observation_id = ANY(@affected))
            """, new { method, affected }, transaction, cancellationToken: token))).ToDictionary(Key);

        var evaluatedKeys = evaluated.Select(Key).ToHashSet();
        var retired = previous.Values.Where(old => old.State != "superseded" &&
            (!rebuilding || old.State == "confirmed") && !evaluatedKeys.Contains(Key(old)))
            .Select(old => new Transition(old.ClaimObservationId, old.DecisionObservationId,
                old.State, "superseded", null)).ToArray();
        var accepted = evaluated.Select(decision => (Decision: decision, Previous: previous.GetValueOrDefault(Key(decision))))
            .Where(change => change.Decision != change.Previous).ToArray();

        var transitions = accepted.Select(change => new Transition(change.Decision.ClaimObservationId,
            change.Decision.DecisionObservationId, change.Previous?.State, change.Decision.State,
            change.Decision.CompetitionScope is null ? null : change.Decision.ReferenceId))
            .Concat(retired).ToArray();
        if (transitions.Length > 0)
            await connection.ExecuteAsync(new CommandDefinition(StoreDecisions, new
            {
                method,
                operation,
                decisions = JsonSerializer.Serialize(accepted.Select(change => change.Decision), Fields),
                retired = JsonSerializer.Serialize(retired, Fields),
                transitions = JsonSerializer.Serialize(transitions, Fields)
            }, transaction, cancellationToken: token));

        await new IdentityPublicationRepair(connection, transaction).RefreshAsync(method, affected, token);
    }

    private static (long Claim, long Decision) Key(IdentityDecision decision) =>
        (decision.ClaimObservationId, decision.DecisionObservationId);

    private sealed record Transition(long ClaimObservationId, long DecisionObservationId,
        string? PreviousState, string CurrentState, string? FingerprintReferenceId);

    // Keep candidate and journal writes in a single statement so that the
    // existing first-proof trigger can see the transition it records.
    private const string StoreDecisions = """
        WITH retired AS (
            UPDATE knowledge.identity_candidate old SET state = proof.current_state, evaluated_at = clock_timestamp()
            FROM jsonb_to_recordset(@retired::jsonb) AS proof(
                claim_observation_id bigint, decision_observation_id bigint, current_state text)
            WHERE old.method = @method AND old.rule_version = 1 AND
                (old.claim_observation_id, old.decision_observation_id) = (proof.claim_observation_id, proof.decision_observation_id)
            RETURNING old.claim_observation_id, old.decision_observation_id
        ), accepted AS (
            INSERT INTO knowledge.identity_candidate (claim_observation_id, decision_observation_id,
                claimant_id, subject_id, reference_id, rule_version, method, state, competition_scope)
            SELECT claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
                   1, @method, state, competition_scope
            FROM jsonb_to_recordset(@decisions::jsonb) AS proof(
                claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
                reference_id text, state text, competition_scope text)
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
            DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id,
                          claimant_id = EXCLUDED.claimant_id, subject_id = EXCLUDED.subject_id,
                          competition_scope = EXCLUDED.competition_scope,
                          evaluated_at = clock_timestamp()
            RETURNING claim_observation_id, decision_observation_id
        )
        INSERT INTO knowledge.identity_resolution_transition
            (claim_observation_id, decision_observation_id, method, rule_version, previous_state, current_state, origin, proof_fingerprint)
        SELECT proof.claim_observation_id, proof.decision_observation_id, @method, 1,
               proof.previous_state, proof.current_state, @operation,
               CASE WHEN proof.fingerprint_reference_id IS NOT NULL THEN
                   sha256(convert_to(jsonb_build_array(proof.claim_observation_id, proof.decision_observation_id,
                                                      proof.fingerprint_reference_id)::text, 'UTF8')) END
        FROM jsonb_to_recordset(@transitions::jsonb) AS proof(claim_observation_id bigint, decision_observation_id bigint,
            previous_state text, current_state text, fingerprint_reference_id text)
        JOIN (SELECT * FROM accepted UNION ALL SELECT * FROM retired) written USING (claim_observation_id, decision_observation_id);
        """;
}
