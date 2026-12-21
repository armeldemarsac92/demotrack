using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class PersonRegistrations(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal async Task RefreshAsync(ProjectionChange change)
    {
        // A withdrawal only reopens registrations actually supported by the
        // withdrawn observations. A replacement includes both editions.
        const string query = """
            WITH inputs AS NOT MATERIALIZED (
                SELECT observation_id, batch_id FROM ingestion.person_observation
            ),
            """ + ProjectionChange.ChangedObservations + """
            SELECT registration.reference_id
            FROM changed JOIN ingestion.person_registration registration ON registration.observation_id = changed.id
            UNION
            SELECT prior.reference_id
            FROM knowledge.identity_candidate prior
            WHERE (prior.method, prior.rule_version) = ('exact_provider_id', 1)
              AND prior.state <> 'superseded'
              AND (prior.claim_observation_id IN (SELECT id FROM changed)
                   OR prior.decision_observation_id IN (SELECT id FROM changed))
            """;
        var keys = await db.QueryAsync<string>(Command(query, change));
        await RecheckAsync(keys.ToArray());
    }

    internal async Task RecheckAsync(string[] keys)
    {
        if (keys.Length == 0)
            return;

        await db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));
        var witnesses = await db.QueryAsync<Witness>(Command("""
            SELECT entity_id AS "EntityId", observation_id AS "ObservationId", authority AS "Authority",
                   identifier AS "Identifier", is_primary AS "IsPrimary", reference_id AS "ReferenceId",
                   document_sha256 AS "DocumentSha256"
            FROM knowledge.registered_person WHERE reference_id = ANY(@keys)
            """, new { keys }));
        var matches = Match(witnesses).ToArray();

        await db.ExecuteAsync(Command("""
            WITH matches AS MATERIALIZED (
                SELECT * FROM unnest(@claims::bigint[], @proofs::bigint[], @claimants::uuid[], @subjects::uuid[],
                    @referenceIds::text[], @states::text[])
                AS decided(claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state)
            ), retired AS (
                UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
                WHERE (old.method, old.rule_version) = ('exact_provider_id', 1) AND old.state <> 'superseded'
                  AND old.reference_id = ANY(@keys)
                  AND NOT EXISTS (SELECT FROM matches WHERE (claim_observation_id, decision_observation_id) =
                      (old.claim_observation_id, old.decision_observation_id))
            )
            INSERT INTO knowledge.identity_candidate AS old (method, rule_version, claim_observation_id,
                decision_observation_id, claimant_id, subject_id, reference_id, state)
            SELECT 'exact_provider_id', 1, claim_observation_id, decision_observation_id,
                claimant_id, subject_id, reference_id, state FROM matches
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method) DO UPDATE
            SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, claimant_id = EXCLUDED.claimant_id,
                subject_id = EXCLUDED.subject_id, evaluated_at = clock_timestamp()
            WHERE (old.state, old.reference_id, old.claimant_id, old.subject_id) IS DISTINCT FROM
                (EXCLUDED.state, EXCLUDED.reference_id, EXCLUDED.claimant_id, EXCLUDED.subject_id)
            """, new
        {
            keys,
            claims = matches.Select(match => match.ClaimObservationId).ToArray(),
            proofs = matches.Select(match => match.DecisionObservationId).ToArray(),
            claimants = matches.Select(match => match.ClaimantId).ToArray(),
            subjects = matches.Select(match => match.SubjectId).ToArray(),
            referenceIds = matches.Select(match => match.ReferenceId).ToArray(),
            states = matches.Select(match => match.State).ToArray()
        }));
    }

    private static IEnumerable<IdentityDecision> Match(IEnumerable<Witness> witnesses)
    {
        foreach (var group in witnesses.GroupBy(witness => (witness.Authority, witness.Identifier)))
        {
            var primary = group.Where(witness => witness.IsPrimary).ToArray();
            var references = group.Where(witness => !witness.IsPrimary).ToArray();
            var independent = primary.Length == 1 && references.Length == 1 &&
                primary[0].DocumentSha256 != references[0].DocumentSha256;
            var state = independent ? "confirmed" : "ambiguous";
            foreach (var anchor in primary)
                foreach (var reference in references)
                    yield return new IdentityDecision(anchor.EntityId, reference.EntityId, anchor.ObservationId,
                        reference.ObservationId, anchor.ReferenceId, state);
        }
    }

    private sealed record Witness(Guid EntityId, long ObservationId, string Authority, string Identifier,
        bool IsPrimary, string ReferenceId, string DocumentSha256);
}
