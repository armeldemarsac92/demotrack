using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalGraph(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken deadline)
{
    private const int MaxNodes = 256;
    private const int MaxEdges = 1000;

    internal static void Map(RouteGroupBuilder routes)
    {
        routes.MapGet("/graph/{id:guid}/neighbors", NeighborsAsync);
        routes.MapGet("/graph/{id:guid}/expand", ExpandAsync);
        routes.MapGet("/graph/path", PathAsync);
        routes.MapGet("/graph/common", CommonAsync);
        routes.MapGet("/graph/edges/{edgeId:long}/evidence", EvidenceAsync);
    }

    private static Task<IResult> NeighborsAsync(Guid id, long? after, int? limit, string? view,
        [AsParameters] GraphFilters filters, NpgsqlDataSource dataSource, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || after is < 0 || limit is < 1 or > 100 || view is not (null or "summary"))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(dataSource, token, async graph =>
        {
            var root = await graph.ResolveAsync(id);
            if (root is null)
                return Results.NotFound();

            var size = limit ?? 25;
            var links = await graph.LinksAsync([(root.Id, root.Kind)], filter, after ?? 0, size + 1, []);
            long? next = links.Length > size ? links[size - 1].EdgeId : null;
            var items = await graph.SummariesAsync(links.Take(size).ToArray());
            return Results.Ok(new { requestedId = id, root, items, next, truncated = next.HasValue });
        }, reusePlan: true);
    }

    private static Task<IResult> CommonAsync(Guid leftId, Guid rightId, int? maxEdges,
        [AsParameters] GraphFilters filters, NpgsqlDataSource dataSource, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || maxEdges is < 2 or > MaxEdges)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(dataSource, token, async graph =>
        {
            var left = await graph.ResolveAsync(leftId);
            if (left is null)
                return Results.NotFound();

            var right = leftId == rightId ? left : await graph.ResolveAsync(rightId);
            if (right is null)
                return Results.NotFound();

            var (items, truncated) = await graph.CommonNeighborsAsync(left, right, filter, maxEdges ?? MaxEdges);
            return Results.Ok(new { leftId, rightId, left, right, items, truncated });
        });
    }

    private async Task<(CommonNeighbor[] Items, bool Truncated)> CommonNeighborsAsync(
        Node left, Node right, Filter filter, int maxEdges)
    {
        var sameRoot = left.Id == right.Id;
        var budget = Math.Min(maxEdges, MaxNodes - (sameRoot ? 1 : 2));
        var leftSize = budget / 2;
        var leftPage = await LinksAsync([(left.Id, left.Kind)], filter, 0, leftSize + 1, []);
        if (leftPage.Length == 0)
            return ([], false);

        // Each side can use the other's unspent budget. For a shared root
        // the left witness also covers the extra edge of an odd budget.
        var rightSize = budget - Math.Min(leftPage.Length, leftSize);
        var rightPage = sameRoot ? leftPage : await LinksAsync([(right.Id, right.Kind)], filter, 0, rightSize + 1, []);
        if (rightPage.Length == 0)
            return ([], false);

        if (leftPage.Length > leftSize && rightPage.Length < rightSize)
        {
            leftSize = budget - rightPage.Length;
            var tail = await LinksAsync([(left.Id, left.Kind)], filter, leftPage[^1].EdgeId, leftSize + 1 - leftPage.Length, []);
            leftPage = [.. leftPage, .. tail];
        }

        var truncated = leftPage.Length > leftSize || rightPage.Length > rightSize;
        var shared = leftPage.Take(leftSize).Select(link => link.NeighborId)
            .Intersect(rightPage.Take(rightSize).Select(link => link.NeighborId)).ToHashSet();
        var leftLinks = leftPage.Take(leftSize).Where(link => shared.Contains(link.NeighborId)).ToArray();
        var rightLinks = rightPage.Take(rightSize).Where(link => shared.Contains(link.NeighborId)).ToArray();

        var rightEdges = await SummariesAsync(rightLinks);
        var leftEdges = sameRoot ? rightEdges[..leftLinks.Length] : await SummariesAsync(leftLinks);
        var byNeighbor = rightEdges.ToLookup(edge => edge.Other(right.Id).Id);
        var items = leftEdges.GroupBy(edge => edge.Other(left.Id))
            .Select(group => new CommonNeighbor(group.Key, group.ToArray(), byNeighbor[group.Key.Id].ToArray()));
        return (items.ToArray(), truncated);
    }

    private static Task<IResult> ExpandAsync(Guid id, int? maxDepth, int? maxNodes, int? maxEdges, string? view,
        [AsParameters] GraphFilters filters, NpgsqlDataSource dataSource, CancellationToken token) =>
        ReadTraversalAsync(id, null, maxDepth ?? 2, maxNodes, maxEdges, view, filters, dataSource, token);

    private static Task<IResult> PathAsync(Guid fromId, Guid toId, int? maxDepth, int? maxNodes, int? maxEdges, string? view,
        [AsParameters] GraphFilters filters, NpgsqlDataSource dataSource, CancellationToken token) =>
        ReadTraversalAsync(fromId, toId, maxDepth ?? 4, maxNodes, maxEdges, view, filters, dataSource, token);

    private static Task<IResult> ReadTraversalAsync(Guid fromId, Guid? toId, int depth, int? maxNodes, int? maxEdges,
        string? view, GraphFilters filters, NpgsqlDataSource dataSource, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || depth is < 1 or > 4 || maxNodes is < 1 or > MaxNodes || maxEdges is < 1 or > MaxEdges ||
            view is not (null or "summary"))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(dataSource, token, async graph =>
        {
            var root = await graph.ResolveAsync(fromId);
            if (root is null)
                return Results.NotFound();

            Node? to = null;
            if (toId is { } target)
            {
                to = target == fromId ? root : await graph.ResolveAsync(target);
                if (to is null)
                    return Results.NotFound();
            }

            var (links, truncated) = await graph.TraverseAsync(root, to?.Id, filter, depth, maxNodes ?? MaxNodes, maxEdges ?? MaxEdges);
            var edges = await graph.SummariesAsync(links ?? []);
            IEnumerable<Node> nodes = links is null ? [] :
                edges.SelectMany(edge => new[] { edge.From, edge.To }).Prepend(root).DistinctBy(node => node.Id);
            return to is null
                ? Results.Ok(new { requestedId = fromId, root, nodes, edges, truncated })
                : Results.Ok(new { fromId, toId, from = root, to, found = links is not null, nodes, edges, truncated });
        }, reusePlan: toId is null);
    }

    private async Task<(Link[]? Links, bool Truncated)> TraverseAsync(Node root, Guid? target, Filter filter,
        int depth, int maxNodes, int maxEdges)
    {
        if (target == root.Id)
            return ([], false);

        var discovered = new Dictionary<Guid, Link?> { [root.Id] = null };
        var used = new HashSet<long>();
        List<Link>? expansion = target is null ? [] : null;
        List<(Guid Id, string Kind)> frontier = [(root.Id, root.Kind)];
        // A small expansion often fills up partway through the next level.
        // Resolve fewer neighbors ahead of the first edge beyond its budget.
        var batchSize = target.HasValue ? 8 : maxNodes == MaxNodes ? 64 : 2;
        for (var level = 0; level < depth && frontier.Count > 0; level++)
        {
            var next = new List<(Guid, string)>();
            foreach (var batch in frontier.Chunk(batchSize))
            {
                var size = maxEdges - used.Count + 1;
                if (target.HasValue)
                    size = Math.Min(size, 32);
                else if (maxNodes < MaxNodes)
                    size = Math.Min(size, maxNodes - discovered.Count + 1);

                await foreach (var link in BatchAsync(batch, filter, size, used, maxEdges))
                {
                    if (!used.Add(link.EdgeId))
                        continue;

                    var isNew = discovered.TryAdd(link.NeighborId, link);
                    if (used.Count > maxEdges || discovered.Count > maxNodes)
                        return (expansion?.ToArray(), true);

                    expansion?.Add(link);
                    if (!isNew)
                        continue;

                    if (link.NeighborId == target)
                    {
                        var path = new Stack<Link>();
                        for (Link? step = link; step is not null; step = discovered[step.RootId])
                            path.Push(step);
                        return (path.ToArray(), false);
                    }

                    next.Add((link.NeighborId, link.NeighborKind));
                }
            }

            frontier = next;
        }

        return (expansion?.ToArray(), frontier.Count > 0);
    }

    // Read one breadth-first batch in discovery order. Parallel relationships
    // can fill a page without reaching the node limit, so continue by edge id.
    private async IAsyncEnumerable<Link> BatchAsync((Guid Id, string Kind)[] roots, Filter filter,
        int size, HashSet<long> used, int maxEdges)
    {
        if (roots.Length > 8)
            size = Math.Min(size, 128);
        var rows = await LinksAsync(roots, filter, 0, size, used);
        var byRoot = rows.ToLookup(link => link.RootId);
        foreach (var root in roots)
        {
            var page = byRoot[root.Id].ToArray();
            var limit = size;
            while (true)
            {
                foreach (var link in page)
                    yield return link;

                if (page.Length < limit)
                    break;

                limit = Math.Min(128, maxEdges - used.Count + 1);
                page = await LinksAsync([root], filter, page[^1].EdgeId, limit, used);
            }
        }
    }

    private static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, CancellationToken token,
        Func<CanonicalGraph, Task<IResult>> read, bool reusePlan = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(deadline.Token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, deadline.Token);
            var graph = new CanonicalGraph(connection, transaction, deadline.Token);
            const string setup = "SET TRANSACTION READ ONLY; SET LOCAL jit = off";
            await connection.ExecuteAsync(graph.Query(reusePlan ? setup + "; SET LOCAL plan_cache_mode = force_generic_plan" : setup));
            var result = await read(graph);
            await transaction.CommitAsync(deadline.Token);
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (NpgsqlException error) when (!token.IsCancellationRequested &&
            (error.InnerException is TimeoutException || error is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private CommandDefinition Query(string sql, object? parameters = null) =>
        new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: deadline);

    private readonly GraphIdentityReads identities = new(connection, transaction, deadline);

    private async Task<Node?> ResolveAsync(Guid id) =>
        await identities.ResolveAsync(id) is { } node ? new Node(node.Id, node.Kind, node.Name) : null;

    private async Task<Link[]> LinksAsync((Guid Id, string Kind)[] roots, Filter filter, long after, int limit,
        HashSet<long> used, ProofKey? proof = null)
    {
        var scopes = (await identities.ScopesAsync(roots, after)).ToDictionary(scope => scope.Id);
        var query = proof is not null ? EvidenceLinks(scopes.Values, proof) : filter.Direction switch
        {
            "outgoing" => Outgoing,
            "incoming" => Incoming,
            _ => Both
        };
        if (query is null)
            return [];

        var cursors = roots.ToDictionary(root => root.Id, _ => after);
        var links = roots.ToDictionary(root => root.Id, _ => new List<Link>());
        var batchSize = limit;

        while (cursors.Count > 0)
        {
            var requested = JsonSerializer.Serialize(roots.Where(root => cursors.ContainsKey(root.Id)).Select(root => new
            {
                id = root.Id,
                kind = root.Kind,
                after = cursors[root.Id],
                members = scopes[root.Id].Members,
                hidden = scopes[root.Id].Hidden,
                additional = scopes[root.Id].Additional
            }));
            var rows = (await connection.QueryAsync<LinkCandidate>(Query(query, new
            {
                scopes = requested,
                excluded = used.ToArray(),
                proofFrom = proof?.FromId,
                proofTo = proof?.ToId,
                proofId = proof?.EdgeId,
                proofType = proof?.RelationshipType,
                limit = batchSize,
                filter.RelationshipType,
                filter.NeighborKind,
                FromDate = filter.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ToDate = filter.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }))).ToLookup(row => row.RootId);

            var neighbors = await identities.ResolveAsync(rows.SelectMany(group => group)
                .Select(row => row.NeighborId).Distinct().ToArray());
            foreach (var rootId in cursors.Keys.ToArray())
            {
                var page = rows[rootId].ToArray();
                var visible = page.Where(row => neighbors.TryGetValue(row.NeighborId, out var neighbor)
                    && neighbor.Id != rootId && (filter.NeighborKind is null || neighbor.Kind == filter.NeighborKind))
                    .Select(row =>
                    {
                        var neighbor = neighbors[row.NeighborId];
                        return new Link(rootId, row.EdgeId, row.Outgoing ? rootId : neighbor.Id,
                            row.Outgoing ? neighbor.Id : rootId, neighbor.Kind, row.RelationshipType);
                    })
                    .OrderBy(link => link.EdgeId).ThenBy(link => link.ToId).ThenBy(link => link.FromId)
                    .DistinctBy(link => link.EdgeId);
                links[rootId].AddRange(visible.Take(limit - links[rootId].Count));
                if (proof is not null || page.Length < batchSize || links[rootId].Count >= limit)
                    cursors.Remove(rootId);
                else
                    cursors[rootId] = page[^1].EdgeId;
            }
            batchSize = Math.Max(batchSize, 16);
        }
        return roots.SelectMany(root => links[root.Id]).ToArray();
    }

    private sealed record LinkCandidate(Guid RootId, long EdgeId, Guid NeighborId, bool Outgoing, string RelationshipType);

    // Preserve edge order per root. Resolve the candidate endpoints together
    // and continue the page when unpublished or self-referential edges are removed.
    private static string SelectLinks(string branches) => $$"""
        SELECT root.id AS RootId, page.*
        FROM jsonb_to_recordset(@scopes::jsonb) AS root(id uuid, kind text, after bigint, members uuid[], hidden bigint[], additional bigint[])
        CROSS JOIN LATERAL (
            SELECT DISTINCT candidate.*
            FROM read_model.territorial_graph_supports(root.kind, root.members, root.after) AS office
            CROSS JOIN LATERAL unnest(root.members) AS member(id)
            CROSS JOIN LATERAL (
                {{branches}}
            ) AS candidate
            ORDER BY candidate.EdgeId
            FETCH FIRST @limit ROWS WITH TIES
        ) AS page
        ORDER BY root.id, page.EdgeId
        """;

    private static string Incident(bool outgoing, bool related = false, bool additional = false, bool proof = false)
    {
        var local = outgoing ? "from_id" : "to_id";
        var other = outgoing ? "to_id" : "from_id";
        // A proof resolves a single physical key. Its related-edge lookup needs
        // only that key's relationship type, independent of the public type.
        var requestedType = proof ? "@proofType" : "@RelationshipType";
        var source = related
            ? $"read_model.graph_related_edges(member.id, {(outgoing ? "true" : "false")}, root.after, coalesce({requestedType}, ''))"
            : "read_model.graph_relation";
        var type = related ? "edge.relationship_type" : "edge.public_type";
        // A proof names both endpoints before alias resolution. An additional office
        // can still reach the edge from a root that isn't either raw endpoint.
        var endpoint = outgoing ? "@proofFrom" : "@proofTo";
        var match = additional
            ? "member.id = root.id AND edge.edge_id = ANY(root.additional)"
            : $"edge.{local} = member.id" + (proof ? $" AND member.id = {endpoint}" : "");
        if (related)
            match += """
                 AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = edge.observation_id)
                 AND NOT EXISTS (
                     SELECT FROM ingestion.observation_document AS linked
                     JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                     WHERE linked.observation_id = edge.observation_id)
                """;
        else if (!proof)
            // Aliases keep their kind. Reject mismatches before resolving the public neighbor.
            match += $$"""
                 AND (@NeighborKind::text IS NULL OR @NeighborKind = (
                     SELECT kind FROM knowledge.identity WHERE id = edge.{{other}}))
                """;
        const string visibleSupport = """
            AND (edge.edge_id <> ALL(root.hidden) OR NOT edge.corroborates)
            AND edge.edge_id <> ALL(office.supporting)
            """;
        var filters = proof ? "AND edge.edge_id = @proofId" : $$"""
               AND (@RelationshipType::text IS NULL OR {{type}} = @RelationshipType)
               AND ((@FromDate::date IS NULL AND @ToDate::date IS NULL)
                    OR (coalesce(edge.effective_from, edge.effective_to, edge.observed_on) IS NOT NULL
                        AND NOT EXISTS (
                            SELECT FROM read_model.graph_position_time AS dates
                            WHERE edge.fact_kind = 'position' AND dates.observation_id = edge.observation_id
                              AND dates.temporal_conflict
                        )))
               AND (@ToDate::date IS NULL OR coalesce(edge.effective_from,
                    CASE WHEN edge.effective_to IS NULL THEN edge.observed_on END, '-infinity'::date) <= @ToDate::date)
               AND (@FromDate::date IS NULL OR coalesce(
                    CASE edge.effective_to_precision
                        WHEN 'year' THEN (date_trunc('year', edge.effective_to) + interval '1 year - 1 day')::date
                        WHEN 'month' THEN (date_trunc('month', edge.effective_to) + interval '1 month - 1 day')::date
                        ELSE edge.effective_to
                    END, CASE WHEN edge.effective_from IS NULL THEN edge.observed_on END, 'infinity'::date) >= @FromDate::date)
            """;
        return $$"""
            (SELECT edge.edge_id AS EdgeId,
                    coalesce(office.anchors[array_position(office.aliases, edge.{{other}})], edge.{{other}}) AS NeighborId,
                    {{(outgoing ? "true" : "false")}} AS Outgoing, {{type}} AS RelationshipType
             FROM {{source}} AS edge
             WHERE {{match}} AND edge.edge_id > root.after AND edge.edge_id <> ALL(@excluded::bigint[])
               {{(related ? "" : visibleSupport)}}
               {{filters}}
             ORDER BY edge.edge_id LIMIT @limit)
            """;
    }

    private static string Incidents(bool outgoing, bool proof = false)
    {
        var edges = Incident(outgoing, proof: proof) + "\nUNION ALL\n" + Incident(outgoing, related: true, proof: proof);
        return outgoing || proof ? edges : edges + "\nUNION ALL\n" + Incident(false, additional: true);
    }

    private static readonly string FromEdges = Incidents(true);
    private static readonly string ToEdges = Incidents(false);
    private static readonly string Outgoing = SelectLinks(FromEdges);
    private static readonly string Incoming = SelectLinks(ToEdges);
    private static readonly string Both = SelectLinks(FromEdges + "\nUNION ALL\n" + ToEdges);

    private static string? EvidenceLinks(IEnumerable<GraphIdentityReads.Scope> scopes, ProofKey proof)
    {
        // The raw endpoints are known. Check visibility with the same branches as
        // neighbor pages, including positions reached via an additional office.
        var branches = new List<string>();
        if (scopes.Any(scope => scope.Members.Contains(proof.FromId)))
            branches.Add(Incidents(true, proof: true));
        if (scopes.Any(scope => scope.Members.Contains(proof.ToId)))
            branches.Add(Incidents(false, proof: true));
        if (scopes.Any(scope => scope.Additional.Contains(proof.EdgeId)))
            branches.Add(Incident(false, additional: true, proof: true));
        return branches.Count == 0 ? null : SelectLinks(string.Join("\nUNION ALL\n", branches));
    }

    private const string DateBounds = """
        CASE edge.effective_from_precision
            WHEN 'year' THEN to_char(edge.effective_from, 'YYYY')
            WHEN 'month' THEN to_char(edge.effective_from, 'YYYY-MM')
            WHEN 'second' THEN edge.effective_from::text || 'T' || right(detail.effective_from_raw, 8)
            ELSE edge.effective_from::text END AS EffectiveFrom,
        CASE edge.effective_to_precision
            WHEN 'year' THEN to_char(edge.effective_to, 'YYYY')
            WHEN 'month' THEN to_char(edge.effective_to, 'YYYY-MM')
            WHEN 'second' THEN edge.effective_to::text || 'T' || right(detail.effective_to_raw, 8)
            ELSE edge.effective_to::text END AS EffectiveTo,
        edge.effective_from_precision AS EffectiveFromPrecision, edge.effective_to_precision AS EffectiveToPrecision,
        coalesce(detail.temporal_conflict, false) AS TemporalConflict
        """;

    private async Task<Edge[]> SummariesAsync(Link[] links)
    {
        if (links.Length == 0)
            return [];

        var rows = await connection.QueryAsync<Description>(Query($$"""
            SELECT edge.edge_id AS EdgeId,
                   origin.kind AS FromKind, origin.display_name AS FromName,
                   target.kind AS ToKind, target.display_name AS ToName,
                   edge.title, edge.observed_on::text AS ObservedOn,
                   proof.assertion_kind AS AssertionKind, {{DateBounds}},
                   hearing.observation_id IS NOT NULL AS IsHearing, hearing.hearing_on::text AS HearingOn,
                   CASE WHEN role.position_kind <> 'elected_mandate' THEN role.affiliation_identity_role END AS AffiliationRole,
                   CASE WHEN edge.fact_kind = 'position' THEN edge.observation_id END AS PositionObservationId
            FROM unnest(@ids::bigint[], @origins::uuid[], @targets::uuid[]) AS link(id, origin, target)
            JOIN read_model.graph_descriptions(@ids) AS edge ON edge.edge_id = link.id
            JOIN read_model.projected_identity AS origin ON origin.entity_id = link.origin
            JOIN read_model.projected_identity AS target ON target.entity_id = link.target
            LEFT JOIN ingestion.observation AS proof
                ON edge.fact_kind = 'position' AND proof.id = edge.observation_id AND proof.assertion_kind = 'declaration'
            LEFT JOIN ingestion.position_observation AS role ON edge.fact_kind = 'position' AND role.observation_id = edge.observation_id
            LEFT JOIN read_model.hearing ON edge.fact_kind = 'position' AND hearing.observation_id = edge.observation_id
            LEFT JOIN read_model.graph_position_time AS detail
                ON edge.fact_kind = 'position' AND detail.observation_id = edge.observation_id
            """, new
        {
            ids = links.Select(link => link.EdgeId).ToArray(),
            origins = links.Select(link => link.FromId).ToArray(),
            targets = links.Select(link => link.ToId).ToArray()
        }));
        var byId = rows.ToDictionary(row => row.EdgeId);
        var positions = byId.Values.Select(row => row.PositionObservationId).OfType<long>().Distinct().ToArray();
        var episodes = positions.Length == 0 ? new Dictionary<long, PositionEpisode>() :
            await PositionEpisodes.ForObservationsAsync(connection, transaction, positions, deadline, identities);
        return links.Select(link =>
        {
            var row = byId[link.EdgeId];
            long? factId = row.PositionObservationId is { } observationId && episodes.TryGetValue(observationId, out var episode)
                ? episode.Id : null;
            return new Edge(link.EdgeId, new(link.FromId, row.FromKind, row.FromName), new(link.ToId, row.ToKind, row.ToName),
                link.RelationshipType, new(row.Title, row.ObservedOn, row.EffectiveFrom, row.EffectiveTo,
                    row.EffectiveFromPrecision, row.EffectiveToPrecision, row.TemporalConflict, row.AssertionKind,
                    row.IsHearing ? new Hearing(row.HearingOn) : null, row.AffiliationRole), factId);
        }).ToArray();
    }

    private sealed record Description(long EdgeId, string FromKind, string FromName, string ToKind, string ToName,
        string? Title, string? ObservedOn, string? AssertionKind, string? EffectiveFrom, string? EffectiveTo,
        string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict, bool IsHearing, string? HearingOn,
        string? AffiliationRole, long? PositionObservationId);

    private sealed record Node(Guid Id, string Kind, string Name);
    private sealed record Link(Guid RootId, long EdgeId, Guid FromId, Guid ToId, string NeighborKind, string RelationshipType)
    {
        public Guid NeighborId => FromId == RootId ? ToId : FromId;
    }

    private sealed record CommonNeighbor(Node Node, Edge[] LeftEdges, Edge[] RightEdges);
    private sealed record Edge(long EdgeId, Node From, Node To, string RelationshipType, Dates Summary,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? FactId)
    {
        public Node Other(Guid root) => From.Id == root ? To : From;
    }

    private sealed record Dates(string? Title, string? ObservedOn, string? EffectiveFrom, string? EffectiveTo,
        string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssertionKind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Hearing? Hearing,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AffiliationRole);
    private sealed record Filter(string Direction, string? RelationshipType, string? NeighborKind, DateOnly? From, DateOnly? To);

    private sealed class GraphFilters
    {
        [FromQuery(Name = "direction")]
        public string? Direction { get; init; }
        [FromQuery(Name = "relationshipType")]
        public string? RelationshipType { get; init; }
        [FromQuery(Name = "neighborKind")]
        public string? NeighborKind { get; init; }
        [FromQuery(Name = "from")]
        public string? From { get; init; }
        [FromQuery(Name = "to")]
        public string? To { get; init; }

        public Filter? Parse()
        {
            if (Direction is not (null or "both" or "incoming" or "outgoing") ||
                NeighborKind is not (null or "person" or "organization") ||
                (RelationshipType is { } type && (type.Length is < 1 or > 80 ||
                    type.Any(value => !char.IsAsciiLetterOrDigit(value) && value is not ('_' or '-')))))
                return null;

            if (!TryParseDate(From, out var from) || !TryParseDate(To, out var to) || from > to)
                return null;

            return new(Direction ?? "both", RelationshipType, NeighborKind, from, to);
        }

        private static bool TryParseDate(string? value, out DateOnly? date)
        {
            date = null;
            if (value is null)
                return true;
            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return false;

            date = parsed;
            return true;
        }
    }
}
