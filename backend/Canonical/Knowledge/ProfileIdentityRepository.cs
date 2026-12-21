using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// A historical key can identify several source records. Resolve only
// published links, under the same snapshot used for the requested facts.
internal sealed class ProfileIdentityRepository(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    private CommandDefinition Command(string sql, object parameters) =>
        new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

    internal async Task<(Guid? First, Guid[] Members)> ResolveAsync(string kind, string id)
    {
        var prefix = $"canonical:{kind}:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        var matches = Guid.TryParse(key, out var guid) ? [guid] :
            (await connection.QueryAsync<Guid>(Command("""
                SELECT registered.id FROM knowledge.identity AS registered
                CROSS JOIN LATERAL (
                    SELECT FROM read_model.detailed_identity(registered.id) LIMIT 1
                ) AS active
                WHERE registered.kind = @kind AND registered.source_entity_id = @key
                ORDER BY registered.id
                """, new { kind, key }))).ToArray();
        if (matches.Length == 0)
            return (null, []);

        if (kind == "organization")
        {
            var members = (await connection.QueryAsync<Guid>(Command(OrganizationMembers, new { matches }))).ToArray();
            return members.Length == 0 ? (null, matches) : (members[0], members);
        }

        // A direct person permalink retains the original source record.
        if (matches.Length == 1)
            return (matches[0], matches);

        var root = await connection.QuerySingleOrDefaultAsync<Guid?>(Command(SharedPersonProfileRoot, new { members = matches }));
        if (root is null)
            return (null, matches);
        var ordered = matches.OrderBy(member => member != root.Value).ToArray();
        return (ordered[0], ordered);
    }

    // Only canonical equivalences carry roles. A legal attachment or a
    // corroborated position alone does not identify a service with its parent.
    private const string OrganizationMembers = """
        WITH resolved AS MATERIALIZED (
            SELECT coalesce(read_model.equivalent_organization_anchor(member.id), member.id) AS root
            FROM unnest(@matches) AS member(id)
        ), shared AS (
            SELECT root FROM resolved GROUP BY root HAVING count(*) = cardinality(@matches)
        )
        SELECT member.id FROM shared
        CROSS JOIN LATERAL (
            SELECT shared.root AS id
            UNION SELECT read_model.equivalent_organization_members(shared.root)
        ) AS member
        ORDER BY member.id <> shared.root, member.id
        """;

    // Every requested record must have a direct, unambiguous link to one public
    // representative. Recheck the veto independently of the graph reader.
    private const string SharedPersonProfileRoot = """
        WITH resolved AS MATERIALIZED (
            SELECT member.id, coalesce((array_agg(link.canonical_id))[1], member.id) AS root,
                   count(DISTINCT link.canonical_id) AS representatives
            FROM unnest(@members) member(id)
            LEFT JOIN LATERAL read_model.person_representatives(member.id) link ON true
            GROUP BY member.id
        ), shared AS (
            SELECT root FROM resolved GROUP BY root
            HAVING count(*) = cardinality(@members) AND bool_and(representatives <= 1)
        )
        SELECT root FROM shared
        WHERE EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = root AND kind = 'person' OFFSET 0)
          AND NOT EXISTS (SELECT FROM read_model.person_representatives(root))
          AND NOT EXISTS (
              SELECT FROM unnest(array_append(@members, root)) l(id)
              JOIN unnest(array_append(@members, root)) r(id) ON l.id < r.id
              WHERE read_model.identity_link_excluded(l.id, r.id)
          )
        """;
}
