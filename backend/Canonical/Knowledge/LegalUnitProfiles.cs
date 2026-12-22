using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// The proof always runs from the register to the organization. The public
// page keeps the existing organization when it is the only one. When several
// are confirmed, the common unit represents them all, in any delivery order.
internal sealed class LegalUnitProfiles(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task<IEnumerable<(Guid Root, Guid Alias)>> RefreshAsync(string[] numbers, IdentityDecision[] decisions)
    {
        var links = new List<Profile>();
        foreach (var group in decisions.Where(d => d.State == "confirmed").GroupBy(d => d.ClaimantId))
        {
            var single = group.Select(d => d.SubjectId).Distinct().Count() == 1;
            foreach (var d in group)
                links.Add(single
                    ? new Profile(d, d.SubjectId, d.ClaimantId, d.DecisionObservationId, d.ClaimObservationId)
                    : new Profile(d, d.ClaimantId, d.SubjectId, d.ClaimObservationId, d.DecisionObservationId));
        }

        await db.ExecuteAsync(new CommandDefinition("""
            WITH desired AS MATERIALIZED (
                SELECT * FROM unnest(@claims::bigint[], @proofs::bigint[], @sirens::text[], @roots::uuid[], @aliases::uuid[],
                                     @rootProofs::bigint[], @aliasProofs::bigint[])
                    AS link(claim_id, proof_id, siren, canonical_id, alias_id, canonical_observation_id, alias_observation_id)
            ), retired AS (
                DELETE FROM knowledge.legal_unit_profile existing
                WHERE existing.siren = ANY(@numbers)
                  AND NOT EXISTS (SELECT FROM desired d WHERE (d.claim_id, d.proof_id) = (existing.claim_id, existing.proof_id))
            )
            INSERT INTO knowledge.legal_unit_profile AS prior
                (claim_id, proof_id, siren, canonical_id, alias_id, canonical_observation_id, alias_observation_id)
            SELECT * FROM desired
            ON CONFLICT (claim_id, proof_id) DO UPDATE SET
                siren = EXCLUDED.siren, canonical_id = EXCLUDED.canonical_id, alias_id = EXCLUDED.alias_id,
                canonical_observation_id = EXCLUDED.canonical_observation_id, alias_observation_id = EXCLUDED.alias_observation_id
            WHERE (prior.siren, prior.canonical_id, prior.alias_id, prior.canonical_observation_id, prior.alias_observation_id)
                IS DISTINCT FROM (EXCLUDED.siren, EXCLUDED.canonical_id, EXCLUDED.alias_id,
                                  EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id)
            """, new
        {
            numbers,
            claims = links.Select(p => p.Decision.ClaimObservationId).ToArray(),
            proofs = links.Select(p => p.Decision.DecisionObservationId).ToArray(),
            sirens = links.Select(p => p.Decision.ReferenceId).ToArray(),
            roots = links.Select(p => p.Root).ToArray(),
            aliases = links.Select(p => p.Alias).ToArray(),
            rootProofs = links.Select(p => p.RootProof).ToArray(),
            aliasProofs = links.Select(p => p.AliasProof).ToArray()
        }, tx, cancellationToken: token));
        return links.Select(link => (link.Root, link.Alias));
    }

    private sealed record Profile(IdentityDecision Decision, Guid Root, Guid Alias, long RootProof, long AliasProof);
}
