using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;
using static Demotrack.Canonical.Knowledge.DirectoryVisibility;

namespace Demotrack.Canonical;

internal static partial class CanonicalDirectoryReads
{
    internal static async Task<IResult> NameMatchesAsync(NpgsqlDataSource dataSource, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var results = await ReadNameMatchesAsync(connection, transaction, [id], token);
        await transaction.CommitAsync(token);
        return results.TryGetValue(id, out var entry) ? Results.Ok(entry.NameMatches) : Results.NotFound();
    }

    private static async Task<Dictionary<Guid, ReviewedName>> ReadNameMatchesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] ids, CancellationToken token)
    {
        if (ids.Length == 0)
            return [];

        var rows = await connection.QueryAsync<NameRow>(new CommandDefinition(NameWitnesses,
            new { ids, version = IdentityCandidateAudit.RuleVersion }, transaction, commandTimeout: 2, cancellationToken: token));
        return rows.GroupBy(row => row.OwnerId).ToDictionary(group => group.Key, group =>
        {
            var owner = group.First();
            var items = group.Where(row => row.Id.HasValue).Select(row =>
                new NameMatch(row.Id!.Value, row.Name!, row.Source!, row.MatchKind!,
                    CanonicalReads.Reference("person", row.Source!, row.Revision!.Value, row.ObservationKey!))).ToArray();
            // The overflow sample is incomplete. Never display it as a ranking.
            var matches = owner.PublicOverflow || items.Length > 20
                ? new NameMatchPage([], items.Length == 21)
                : new NameMatchPage(items, false);
            return new ReviewedName(owner.OwnerSource, matches);
        });
    }

    private sealed record NameMatch(Guid Id, string Name, string Source, string MatchKind, string? SourceReference);
    private sealed record NameMatchPage(NameMatch[] Items, bool Overflow);
    private sealed record ReviewedName(string Source, NameMatchPage NameMatches);
    private sealed record NameRow(Guid OwnerId, string OwnerSource, bool PublicOverflow, Guid? Id,
        string? Name, string? Source, long? Revision, string? ObservationKey, string? MatchKind);

    // Revalidate both observations with the same public directory rule. No
    // suggestion can introduce an alias, change a graph node or inherit facts.
    private const string NameWitnesses = $$"""
        {{CurrentDirectoryRevisions}}, requested AS MATERIALIZED (
            SELECT id FROM unnest(@ids) AS inputs(id)
        ), reviewed AS MATERIALIZED (
            SELECT review.entity_id, review.observation_id, review.public_overflow, review.candidates
            FROM requested
            JOIN knowledge.identity_candidate_review AS review ON review.entity_id = requested.id
            WHERE review.rule_version = @version AND review.outcome IN ('candidate', 'overflow')
        ), comparisons AS MATERIALIZED (
            SELECT review.entity_id, item."MemberId" AS member_id,
                   item."MemberObservationId" AS proof_id, item."MatchKind" AS match_kind
            FROM reviewed AS review
            CROSS JOIN LATERAL jsonb_to_recordset(review.candidates) AS item(
                "MemberId" uuid, "MemberObservationId" bigint, "RepresentativeId" uuid, "MatchKind" text)
            WHERE item."MemberId" = item."RepresentativeId"
        ), visible AS MATERIALIZED (
            SELECT person.*
            FROM (SELECT id FROM requested UNION SELECT member_id FROM comparisons) AS target
            {{VisiblePersonById}}
        ), peers AS (
            SELECT pair.entity_id AS owner_id, member.entity_id, member.display_name, member.source,
                   coalesce(retained.revision, proof_batch.revision) AS revision, proof.external_id, pair.match_kind
            FROM comparisons AS pair
            JOIN visible AS member ON (member.entity_id, member.observation_id) = (pair.member_id, pair.proof_id)
            JOIN ingestion.observation AS proof ON proof.id = member.observation_id
            JOIN ingestion.batch AS proof_batch ON proof_batch.id = proof.batch_id
            LEFT JOIN read_model.admitted_origin AS retained ON retained.observation_id = proof.id
            WHERE NOT read_model.identity_link_excluded(pair.entity_id, pair.member_id)
        )
        SELECT owner.entity_id AS OwnerId, owner.source AS OwnerSource, coalesce(review.public_overflow, false) AS PublicOverflow,
               peer.entity_id AS Id, peer.display_name AS Name, peer.source AS Source, peer.revision AS Revision,
               peer.external_id AS ObservationKey, peer.match_kind AS MatchKind
        FROM requested
        JOIN visible AS owner ON owner.entity_id = requested.id
        LEFT JOIN reviewed AS review ON (review.entity_id, review.observation_id) = (owner.entity_id, owner.observation_id)
        LEFT JOIN peers AS peer ON peer.owner_id = review.entity_id
        ORDER BY owner.entity_id, (peer.match_kind = 'normalized') DESC, peer.display_name COLLATE "C", peer.entity_id
        """;
}
