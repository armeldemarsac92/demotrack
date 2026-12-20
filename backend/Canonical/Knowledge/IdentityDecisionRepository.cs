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

    internal async Task<IndependentIdentityAnchors> AnchorsAsync(Guid[] ids, CancellationToken token)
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
        return new IndependentIdentityAnchors(anchors);
    }

    internal Task SaveAsync(string method, long[] affected, IEnumerable<IdentityDecision> current, string operation,
        CancellationToken token, bool rebuilding = false)
    {
        var decisions = JsonSerializer.Serialize(current, Fields);
        return connection.ExecuteAsync(new CommandDefinition(StoreDecisions,
            new { method, affected, decisions, operation, rebuilding }, transaction, cancellationToken: token));
    }

    private const string StoreDecisions = """
        WITH evaluated AS MATERIALIZED (
            SELECT * FROM jsonb_to_recordset(@decisions::jsonb) AS proof(
                claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
                reference_id text, state text, competition_scope text)
        ), previous AS MATERIALIZED (
            SELECT * FROM knowledge.identity_candidate WHERE method = @method AND rule_version = 1
              AND (claim_observation_id = ANY(@affected) OR decision_observation_id = ANY(@affected))
        ), retired AS (
            UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
            WHERE old.method = @method AND old.rule_version = 1 AND old.state <> 'superseded'
              AND (old.claim_observation_id = ANY(@affected) OR old.decision_observation_id = ANY(@affected))
              AND (NOT @rebuilding OR old.state = 'confirmed')
              AND NOT EXISTS (SELECT FROM evaluated WHERE (claim_observation_id, decision_observation_id) =
                  (old.claim_observation_id, old.decision_observation_id))
            RETURNING old.claim_observation_id, old.decision_observation_id, old.state
        ), accepted AS (
            INSERT INTO knowledge.identity_candidate AS link (claim_observation_id, decision_observation_id,
                claimant_id, subject_id, reference_id, rule_version, method, state, competition_scope)
            SELECT claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
                   1, @method, state, competition_scope FROM evaluated
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
            DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id,
                          claimant_id = EXCLUDED.claimant_id, subject_id = EXCLUDED.subject_id,
                          competition_scope = EXCLUDED.competition_scope,
                          evaluated_at = clock_timestamp()
            WHERE (link.state, link.reference_id, link.claimant_id, link.subject_id, link.competition_scope) IS DISTINCT FROM
                  (EXCLUDED.state, EXCLUDED.reference_id, EXCLUDED.claimant_id, EXCLUDED.subject_id, EXCLUDED.competition_scope)
            RETURNING link.claim_observation_id, link.decision_observation_id, link.state
        )
        INSERT INTO knowledge.identity_resolution_transition
            (claim_observation_id, decision_observation_id, method, rule_version, previous_state, current_state, origin, proof_fingerprint)
        SELECT proof.claim_observation_id, proof.decision_observation_id, @method, 1,
               previous.state, proof.state, @operation,
               CASE WHEN evaluated.competition_scope IS NOT NULL THEN
                   sha256(convert_to(jsonb_build_array(proof.claim_observation_id, proof.decision_observation_id,
                                                      evaluated.reference_id)::text, 'UTF8')) END
        FROM (SELECT * FROM accepted UNION ALL SELECT * FROM retired) proof
        LEFT JOIN previous USING (claim_observation_id, decision_observation_id)
        LEFT JOIN evaluated USING (claim_observation_id, decision_observation_id);

        SELECT knowledge.refresh_decision_members(@method, @affected);
        """;
}
