using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class GraphIdentityReads(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken token)
{
    internal sealed record Node(Guid Id, string Kind, string Name);
    internal sealed record Scope
    {
        public required Guid Id { get; init; }
        public required Guid[] Members { get; init; }
        public required long[] Hidden { get; init; }
        public required long[] Additional { get; init; }
    }

    private sealed record Registration(Guid Id, string Kind);
    private sealed record Anchor(Guid Id, Guid AnchorId);

    private readonly Dictionary<Guid, Node?> resolved = [];

    private CommandDefinition Query(string sql, object parameters) =>
        new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

    internal async Task<Node?> ResolveAsync(Guid id)
    {
        await ResolveAsync([id]);
        return resolved[id];
    }

    internal async Task<Dictionary<Guid, Node>> ResolveAsync(Guid[] ids)
    {
        var pending = ids.Distinct().Where(id => !resolved.ContainsKey(id)).ToArray();
        if (pending.Length > 0)
        {
            foreach (var id in pending)
                resolved.Add(id, null);

            var registered = (await connection.QueryAsync<Registration>(Query("""
                SELECT id, kind FROM knowledge.identity WHERE id = ANY(@pending)
                """, new { pending }))).ToArray();
            var people = registered.Where(row => row.Kind == "person").Select(row => row.Id).ToArray();
            var organizations = registered.Where(row => row.Kind == "organization").Select(row => row.Id).ToArray();

            if (people.Length > 0)
            {
                var rows = await connection.QueryAsync<(Guid Requested, Guid Id, string Kind, string Name)>(Query("""
                    SELECT requested.id, person.entity_id, person.kind, person.display_name
                    FROM unnest(@people::uuid[]) requested(id)
                    CROSS JOIN LATERAL read_model.resolve_public_graph_node(requested.id) person
                    """, new { people }));
                foreach (var row in rows)
                    resolved[row.Requested] = new Node(row.Id, row.Kind, row.Name);
            }

            if (organizations.Length > 0)
            {
                var anchors = (await connection.QueryAsync<Anchor>(Query("""
                    SELECT requested_id AS Id, anchor_id AS AnchorId
                    FROM read_model.graph_organization_anchor WHERE requested_id = ANY(@organizations)
                    """, new { organizations }))).ToArray();
                var endpoints = anchors.SelectMany(row => new[] { row.Id, row.AnchorId }).Distinct().ToArray();
                var published = (await connection.QueryAsync<Node>(Query("""
                    SELECT entity_id AS Id, kind, display_name AS Name
                    FROM read_model.published_identity
                    WHERE entity_id = ANY(@endpoints)
                    """, new { endpoints }))).ToDictionary(row => row.Id);
                foreach (var anchor in anchors)
                {
                    if (published.TryGetValue(anchor.Id, out var requested))
                        resolved[anchor.Id] = published.GetValueOrDefault(anchor.AnchorId, requested);
                }
            }
        }

        return ids.Distinct().Where(id => resolved[id] is not null).ToDictionary(id => id, id => resolved[id]!);
    }

    internal async Task<Scope[]> ScopesAsync((Guid Id, string Kind)[] roots, long after)
    {
        var result = new List<Scope>();
        var people = roots.Where(root => root.Kind == "person").Select(root => root.Id).Distinct().ToArray();
        var organizations = roots.Where(root => root.Kind == "organization").Select(root => root.Id).Distinct().ToArray();
        if (people.Length > 0)
            result.AddRange(await PersonScopesAsync(people, after));

        if (organizations.Length > 0)
        {
            var candidates = (await connection.QueryAsync<Scope>(Query("""
                WITH offices AS MATERIALIZED (
                    SELECT root.id, ARRAY[root.id] || ARRAY(
                        SELECT candidate.alias_id FROM read_model.graph_organization_office candidate
                        WHERE candidate.canonical_id = root.id
                    ) AS offices
                    FROM unnest(@organizations::uuid[]) root(id)
                ), positions AS MATERIALIZED (
                    SELECT root.*, root.offices || ARRAY(
                        SELECT pair.alias_id FROM read_model.graph_organization_consolidated_position pair
                        WHERE pair.anchor_id = root.id
                    ) AS members
                    FROM offices root
                )
                SELECT root.id, root.members,
                       ARRAY(
                           SELECT pair.supporting_edge_id FROM read_model.graph_organization_consolidated_position pair
                           WHERE pair.anchor_id = root.id AND pair.supporting_edge_id > @after
                           UNION ALL
                           SELECT pair.supporting_edge_id FROM read_model.graph_organization_dated_support pair
                           WHERE (pair.anchor_id = ANY(root.offices) OR pair.alias_id = ANY(root.offices))
                             AND pair.supporting_edge_id > @after
                       ) AS hidden,
                       ARRAY(
                           SELECT DISTINCT pair.primary_edge_id FROM read_model.graph_organization_dated_primary pair
                           WHERE pair.alias_id = ANY(root.offices) AND pair.anchor_id <> ALL(root.members)
                             AND pair.primary_edge_id > @after
                       ) AS additional
                FROM positions root
                """, new { organizations, after }))).ToArray();
            result.AddRange(await VerifiedScopesAsync(candidates));
        }
        return result.ToArray();
    }

    private async Task<Scope[]> PersonScopesAsync(Guid[] people, long after)
    {
        // Restored databases also hide supporting edges of historical position pairs.
        if (await connection.ExecuteScalarAsync<bool>(Query(
            "SELECT to_regclass('knowledge.identity_publication_link') IS NOT NULL", new { })))
        {
            var groups = (await connection.QueryAsync<Scope>(Query("""
                SELECT requested.id, incidence.members, incidence.hidden, incidence.additional
                FROM unnest(@people::uuid[]) requested(id)
                CROSS JOIN LATERAL read_model.graph_incidence(requested.id, 'person', @after) incidence
                """, new { people, after }))).ToArray();
            foreach (var group in groups)
            {
                // Incidence has already resolved each public alias in this snapshot.
                if (resolved.TryGetValue(group.Id, out var root) && root?.Id == group.Id)
                    foreach (var member in group.Members)
                        resolved.TryAdd(member, root);
            }
            return groups;
        }

        // A confirmed decision is a candidate key only. ResolveAsync rechecks
        // live proofs, exclusions, competing anchors and current publication.
        var candidates = (await connection.QueryAsync<(Guid Root, Guid Alias)>(Query("""
            SELECT canonical_id, alias_id FROM knowledge.confirmed_identity_pair
            WHERE canonical_id = ANY(@people)
            """, new { people }))).ToLookup(link => link.Root, link => link.Alias);
        return await VerifiedScopesAsync(people.Select(id => new Scope
        {
            Id = id,
            Members = [id, .. candidates[id]],
            Hidden = [],
            Additional = []
        }).ToArray());
    }

    private async Task<Scope[]> VerifiedScopesAsync(Scope[] candidates)
    {
        var members = await ResolveAsync(candidates.SelectMany(scope => scope.Members).Distinct().ToArray());
        return candidates.Select(scope => scope with
        {
            Members = scope.Members.Distinct().Where(id => id == scope.Id ||
                (members.TryGetValue(id, out var node) && node.Id == scope.Id)).ToArray()
        }).ToArray();
    }
}
