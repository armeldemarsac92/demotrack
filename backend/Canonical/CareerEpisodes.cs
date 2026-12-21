using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private sealed record EpisodePair(long Primary, long Support, bool SameEpisode);
    private sealed record MandatePair(long Claim, long Decision);

    private sealed record CareerEpisodes(HashSet<long> Additional, HashSet<long> Hidden,
        Dictionary<long, long[]> Witnesses);

    // Proposed observations participate in ordering only. They are never counted
    // or delivered without their link and both public documents on this page.
    private sealed record CareerPlan(List<MandatePair> Mandates, List<EpisodePair> Reviewed, bool Person, bool Collapse)
    {
        public bool HasMandates { get; } = Mandates.Count != 0;
        public long[] Proposals => Collapse
            ? Mandates.SelectMany(m => new[] { m.Claim, m.Decision }).Concat(Reviewed.Select(r => r.Primary)).Distinct().ToArray()
            : [];

        public List<MandatePair> TakeMandates(long[] chunk)
        {
            var relevant = chunk.ToHashSet();
            // Include competitors even when their position would be on another page.
            int previous;
            do
            {
                previous = relevant.Count;
                foreach (var pair in Mandates)
                    if (relevant.Contains(pair.Claim) || relevant.Contains(pair.Decision))
                    {
                        relevant.Add(pair.Claim);
                        relevant.Add(pair.Decision);
                    }
                foreach (var pair in Reviewed)
                    if (relevant.Contains(pair.Primary) || relevant.Contains(pair.Support))
                    {
                        relevant.Add(pair.Primary);
                        relevant.Add(pair.Support);
                    }
            } while (previous != relevant.Count);
            // The cursor and its proof reads share a repeatable-read transaction.
            var selected = Mandates.Where(m => relevant.Contains(m.Claim)).ToList();
            Mandates.RemoveAll(m => relevant.Contains(m.Claim));
            return selected;
        }
    }

    private static string CareerCandidates(string requested) => $"""
        SELECT observation_id, bool_and(proposed) AS proposed
        FROM (
            SELECT observation_id, false AS proposed FROM ({requested}) AS direct
            UNION ALL SELECT unnest(@episodePositions::bigint[]), true
        ) AS positions GROUP BY observation_id
        """;

    private static async Task<CareerPlan> CareerPlanAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] members, bool person, CancellationToken token, bool collapse = true)
    {
        var endpoint = person ? "person_id" : "organization_id";
        var mandates = (await connection.QueryAsync<MandatePair>(new CommandDefinition($"""
            WITH requested AS MATERIALIZED (
                SELECT role.observation_id FROM read_model.projected_position role
                JOIN ingestion.position_observation detail USING (observation_id)
                WHERE role.{endpoint} = ANY(@members) AND detail.mandate_basis IS NOT NULL
            )
            SELECT link.claim_observation_id AS Claim, link.decision_observation_id AS Decision
            FROM knowledge.identity_candidate link
            WHERE (link.method, link.rule_version, link.state) = ('dated_mandate', 1, 'confirmed')
              AND (link.claim_observation_id IN (SELECT observation_id FROM requested)
                OR link.decision_observation_id IN (SELECT observation_id FROM requested))
            """, new { members }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();

        List<EpisodePair> pairs = [];
        // The restored V register contains other explicitly adjudicated official episodes.
        // Its corroboration routine already rechecks publication and competition.
        var restored = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT to_regprocedure('read_model.current_position_corroboration(bigint,text)') IS NOT NULL",
            transaction: transaction, cancellationToken: token));
        if (restored)
        {
            pairs.AddRange(await connection.QueryAsync<EpisodePair>(new CommandDefinition($"""
                SELECT DISTINCT fact.representative_observation_id AS Primary, fact.evidence_observation_id AS Support,
                       true AS SameEpisode
                FROM read_model.projected_position role
                JOIN ingestion.position_observation detail USING (observation_id)
                CROSS JOIN LATERAL read_model.current_position_corroboration(role.observation_id, detail.position_kind) fact
                WHERE role.{endpoint} = ANY(@members)
                  AND (detail.position_kind = 'ministerial_cabinet'
                       OR (detail.position_kind = 'elected_mandate' AND EXISTS (
                          SELECT FROM knowledge.dated_official_position_fact old
                          WHERE role.observation_id IN (old.primary_observation_id, old.supporting_observation_id)
                            AND NOT knowledge.regional_affiliation_retyped(old.primary_observation_id, old.supporting_observation_id))))
                  AND fact.representative_observation_id <> fact.evidence_observation_id
                """, new { members }, transaction, commandTimeout: 2, cancellationToken: token)));
            var scope = person ? "pair.canonical_id = ANY(@members)" :
                "pair.organization_anchor_id = ANY(@members) OR pair.organization_alias_id = ANY(@members)";
            pairs.AddRange(await connection.QueryAsync<EpisodePair>(new CommandDefinition($"""
                SELECT lead.observation_id AS Primary, witness.observation_id AS Support, true AS SameEpisode
                FROM read_model.consolidated_graph_position pair
                JOIN read_model.graph_edge lead ON lead.edge_id = pair.primary_edge_id
                JOIN read_model.graph_edge witness ON witness.edge_id = pair.supporting_edge_id
                WHERE ({scope}) AND NOT pair.organization_position_only
                """, new { members }, transaction, commandTimeout: 2, cancellationToken: token)));
        }

        // A government dossier attests the exact observed assignment and its
        // declared mandate. Keep different appointments as separate episodes.
        if (person && members.Length > 1)
        {
            pairs.AddRange(await connection.QueryAsync<EpisodePair>(new CommandDefinition("""
                SELECT dossier.assignment_id AS Primary, mandate.id AS Support, true AS SameEpisode
                FROM unnest(@members::uuid[]) AS member(id)
                CROSS JOIN LATERAL (
                    SELECT assignment_id, array_agg(DISTINCT mandate_id) AS mandates
                    FROM read_model.government_dossier current
                    WHERE current.canonical_id = member.id
                    GROUP BY assignment_id
                    HAVING count(DISTINCT appointment_id) = 1
                ) dossier
                CROSS JOIN LATERAL unnest(dossier.mandates) mandate(id)
                """, new { members }, transaction, commandTimeout: 2, cancellationToken: token)));
        }

        var activities = person && members.Length > 1
            ? await DeclaredActivitiesAsync(connection, transaction, members, token)
            : [];

        if (pairs.Count > 0 || activities.Length > 0)
        {
            var ids = pairs.SelectMany(pair => new[] { pair.Primary, pair.Support })
                .Concat(activities.SelectMany(group => group.Select(role => role.ObservationId))).Distinct().ToArray();
            var visible = await CareerVisibleKeysAsync(connection, transaction, ids, token);
            pairs.RemoveAll(pair => !visible.Contains(pair.Primary) || !visible.Contains(pair.Support));
            pairs.AddRange(await RepeatedActivitiesAsync(connection, transaction, activities, visible, token));
        }
        return new(mandates, pairs, person, collapse);
    }

    private static async Task<CareerEpisodes> CareerEpisodesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CareerPlan plan, long[] chunk, CancellationToken token)
    {
        var pairs = plan.Reviewed;
        if (plan.Mandates.Count != 0 && plan.TakeMandates(chunk) is { Count: > 0 } mandates)
        {
            var proofs = await connection.QueryAsync<EpisodePair>(new CommandDefinition("""
                SELECT CASE WHEN detail.mandate_basis = 'Appointment' THEN pair.decision_observation_id
                             ELSE pair.claim_observation_id END AS Primary,
                       CASE WHEN detail.mandate_basis = 'Appointment' THEN pair.claim_observation_id
                             ELSE pair.decision_observation_id END AS Support,
                       pair.same_episode AS SameEpisode
                FROM unnest(@claims::bigint[], @decisions::bigint[]) AS c(claim_observation_id, decision_observation_id)
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.mandate_identity visible
                    WHERE (visible.claim_observation_id, visible.decision_observation_id) =
                          (c.claim_observation_id, c.decision_observation_id)
                    LIMIT 1
                ) pair
                JOIN ingestion.position_observation detail ON detail.observation_id = pair.claim_observation_id
                """, new
            {
                claims = mandates.Select(m => m.Claim).ToArray(),
                decisions = mandates.Select(m => m.Decision).ToArray()
            }, transaction, commandTimeout: 2, cancellationToken: token));
            var ids = proofs.SelectMany(pair => new[] { pair.Primary, pair.Support }).Distinct().ToArray();
            var visible = await CareerVisibleKeysAsync(connection, transaction, ids, token);
            pairs.AddRange(proofs.Where(pair => visible.Contains(pair.Primary) && visible.Contains(pair.Support)));
        }

        var current = pairs.Distinct().GroupBy(pair => (Math.Min(pair.Primary, pair.Support), Math.Max(pair.Primary, pair.Support)))
            .SelectMany(group => group.Count() == 1 ? group.AsEnumerable() : group.Where(pair => !pair.SameEpisode))
            .ToArray();
        // If two adjudications propose different representatives for a witness,
        // keep both episodes until their competition is resolved.
        var ambiguous = current.Where(pair => pair.SameEpisode).GroupBy(pair => pair.Support)
            .Where(group => group.Select(pair => pair.Primary).Distinct().Count() > 1).Select(group => group.Key).ToHashSet();
        var matches = current.Where(pair => pair.SameEpisode && !ambiguous.Contains(pair.Support)).ToArray();
        var representatives = matches.Select(pair => pair.Primary).ToHashSet();
        matches = matches.Where(pair => !representatives.Contains(pair.Support)).ToArray();
        var additional = plan.Collapse ? matches.Select(pair => pair.Primary) : [];
        if (plan.Person && plan.Collapse)
            additional = additional.Concat(current.Where(pair => !pair.SameEpisode).SelectMany(pair => new[] { pair.Primary, pair.Support }));
        var witnesses = matches.Select(pair => (Id: pair.Primary, Witness: pair.Support))
            .Concat(plan.Collapse ? [] : matches.Select(pair => (Id: pair.Support, Witness: pair.Primary)))
            .GroupBy(pair => pair.Id).ToDictionary(group => group.Key, group => group.Select(pair => pair.Witness).Distinct().ToArray());
        return new(additional.ToHashSet(), plan.Collapse ? matches.Select(pair => pair.Support).ToHashSet() : [], witnesses);
    }
}
