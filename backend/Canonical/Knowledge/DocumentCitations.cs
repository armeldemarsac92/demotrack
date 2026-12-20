using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class DocumentCitations
{
    internal sealed record Proof(Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
        string ReferenceId)
    {
        internal Proof Reverse() => new(SubjectId, ClaimantId, DecisionObservationId, ClaimObservationId, ReferenceId);
    }

    internal static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string operation, CancellationToken token)
    {
        CommandDefinition Command(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, cancellationToken: token);

        // An unrelated edition can still introduce or revoke an independent
        // anchor. Only act/role blocks with an actual pointer need a lookup.
        if (!await connection.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.named_act WHERE cardinality(cited_acts) > 0)
                OR EXISTS (SELECT FROM knowledge.identity_candidate
                           WHERE method = 'named_document_citation' AND state <> 'superseded')
            """)))
            return;

        await connection.ExecuteAsync(Command("SELECT pg_advisory_xact_lock(501794120947239668)"));
        var proofs = (await connection.QueryAsync<Proof>(Command(CurrentProofs))).ToHashSet();
        var confirmed = (await connection.QueryAsync<Proof>(Command(ConfirmedProofs))).ToHashSet();
        var rebuilding = operation == "rebuild_repair";
        if (proofs.Count == 0 && confirmed.Count == 0 && rebuilding)
            return;

        var ids = proofs.SelectMany(p => new[] { p.ClaimantId, p.SubjectId }).Distinct().ToArray();
        var anchors = ids.Length == 0 ? [] :
            (await connection.QueryAsync<(Guid, Guid)>(Command(Anchors, new { ids }))).ToHashSet();

        var current = Orient(proofs, confirmed, anchors);
        var links = current.Select(p => (p.ClaimantId, p.SubjectId)).Concat(anchors).ToHashSet();
        var evaluated = current.Where(p => !rebuilding || confirmed.Contains(p)).Select(p => new
        {
            claimant_id = p.ClaimantId,
            subject_id = p.SubjectId,
            claim_observation_id = p.ClaimObservationId,
            decision_observation_id = p.DecisionObservationId,
            reference_id = p.ReferenceId,
            state = Conflicts(p, links) ? "ambiguous" : "confirmed"
        });

        await connection.ExecuteAsync(Command(StoreDecisions, new
        {
            decisions = JsonSerializer.Serialize(evaluated),
            operation,
            rebuilding
        }));
    }

    // A replay must keep the original direction when the very same citation survives.
    private static HashSet<Proof> Orient(HashSet<Proof> proofs, HashSet<Proof> confirmed, HashSet<(Guid, Guid)> anchors)
    {
        var roots = anchors.Select(pair => pair.Item1).ToHashSet();
        return proofs.Select(proof =>
        {
            if (confirmed.Contains(proof))
                return proof;
            var reverse = proof.Reverse();
            return confirmed.Contains(reverse) || roots.Contains(proof.SubjectId) && !roots.Contains(proof.ClaimantId)
                ? reverse : proof;
        }).ToHashSet();
    }

    internal static bool Conflicts(Proof proof, IEnumerable<(Guid Root, Guid Alias)> links) =>
        links.Any(link => link.Alias == proof.ClaimantId || link.Root == proof.SubjectId ||
            link.Alias == proof.SubjectId && link.Root != proof.ClaimantId);

    private const string CurrentProofs = """
        SELECT claimant_id AS "ClaimantId", subject_id AS "SubjectId",
               claim_observation_id AS "ClaimObservationId", decision_observation_id AS "DecisionObservationId",
               reference_id AS "ReferenceId"
        FROM knowledge.named_document_citation_candidate
        """;

    private const string ConfirmedProofs = """
        SELECT claimant_id AS "ClaimantId", subject_id AS "SubjectId",
               claim_observation_id AS "ClaimObservationId", decision_observation_id AS "DecisionObservationId",
               reference_id AS "ReferenceId"
        FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('named_document_citation', 1, 'confirmed')
        """;

    private const string Anchors = """
        SELECT canonical_id, alias_id FROM (
            SELECT canonical_id, alias_id FROM read_model.identified_person_link
            UNION ALL SELECT canonical_id, alias_id FROM read_model.career_identity
            UNION ALL SELECT canonical_id, alias_id FROM read_model.cited_assignment
            UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor
        ) links WHERE canonical_id = ANY(@ids) OR alias_id = ANY(@ids)
        """;

    private const string StoreDecisions = """
        WITH evaluated AS MATERIALIZED (
            SELECT * FROM jsonb_to_recordset(@decisions::jsonb) AS proof(
                claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
                reference_id text, state text)
        ), previous AS MATERIALIZED (
            SELECT * FROM knowledge.identity_candidate WHERE method = 'named_document_citation' AND rule_version = 1
        ), retired AS (
            UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
            WHERE old.method = 'named_document_citation' AND old.rule_version = 1 AND old.state <> 'superseded'
              AND (NOT @rebuilding OR old.state = 'confirmed')
              AND NOT EXISTS (SELECT FROM evaluated WHERE (claim_observation_id, decision_observation_id) =
                  (old.claim_observation_id, old.decision_observation_id))
            RETURNING old.claim_observation_id, old.decision_observation_id, old.state
        ), accepted AS (
            INSERT INTO knowledge.identity_candidate AS link (claim_observation_id, decision_observation_id,
                claimant_id, subject_id, reference_id, rule_version, method, state)
            SELECT claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
                   1, 'named_document_citation', state FROM evaluated
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
            DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
            WHERE (link.state, link.reference_id) IS DISTINCT FROM (EXCLUDED.state, EXCLUDED.reference_id)
            RETURNING link.claim_observation_id, link.decision_observation_id, link.state
        )
        INSERT INTO knowledge.identity_resolution_transition
            (claim_observation_id, decision_observation_id, method, rule_version, previous_state, current_state, origin)
        SELECT proof.claim_observation_id, proof.decision_observation_id, 'named_document_citation', 1,
               previous.state, proof.state, @operation
        FROM (SELECT * FROM accepted UNION ALL SELECT * FROM retired) proof
        LEFT JOIN previous USING (claim_observation_id, decision_observation_id);

        DO $refresh$
        BEGIN
            IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
                PERFORM knowledge.refresh_identity_publication(ARRAY(
                    SELECT DISTINCT subject_id FROM knowledge.identity_candidate
                    WHERE method = 'named_document_citation' AND rule_version = 1
                ));
            END IF;
        END;
        $refresh$;
        """;
}
