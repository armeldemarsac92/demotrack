using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalGraphEndpoints
{
    private const int MaxDepth = 4;
    private const int MaxNodes = 256;
    private const int MaxEdges = 1000;
    private const int MaxPageSize = 100;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/graph");
        routes.MapGet("/{id:guid}/neighbors", NeighborsAsync);
        routes.MapGet("/{id:guid}/expand", ExpandAsync);
        routes.MapGet("/path", PathAsync);
        routes.MapGet("/common", CommonAsync);
    }

    private static Task<IResult> NeighborsAsync(Guid id, long? after, int? limit,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || after is < 0 || limit is < 1 or > MaxPageSize)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var root = await session.ResolveAsync(id, deadline);
            if (root is null)
                return Results.NotFound();

            var size = limit ?? 25;
            var edges = await session.NeighborsAsync(root.Id, filter, after ?? 0, size + 1, deadline);
            var truncated = edges.Count > size;
            return Results.Ok(new
            {
                requestedId = id,
                root,
                items = edges.Take(size).ToArray(),
                next = truncated ? edges[size - 1].EdgeId : (long?)null,
                truncated
            });
        });
    }

    private static Task<IResult> ExpandAsync(Guid id, int? maxDepth, int? maxNodes, int? maxEdges,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        var limits = TraversalLimits.Parse(maxDepth ?? 2, maxNodes, maxEdges);
        if (filter is null || limits is null)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var root = await session.ResolveAsync(id, deadline);
            if (root is null)
                return Results.NotFound();

            var result = await TraverseAsync(session, root, null, filter, limits, deadline);
            return Results.Ok(new { requestedId = id, root, result.Nodes, result.Edges, result.Truncated });
        });
    }

    private static Task<IResult> PathAsync(Guid fromId, Guid toId, int? maxDepth, int? maxNodes, int? maxEdges,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        var limits = TraversalLimits.Parse(maxDepth ?? MaxDepth, maxNodes, maxEdges);
        if (filter is null || limits is null)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var from = await session.ResolveAsync(fromId, deadline);
            if (from is null)
                return Results.NotFound();

            var to = fromId == toId ? from : await session.ResolveAsync(toId, deadline);
            if (to is null)
                return Results.NotFound();

            var result = await TraverseAsync(session, from, to.Id, filter, limits, deadline);
            return Results.Ok(new { fromId, toId, from, to, result.Found, result.Nodes, result.Edges, result.Truncated });
        });
    }

    private static Task<IResult> CommonAsync(Guid leftId, Guid rightId, int? maxEdges,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || maxEdges is < 2 or > MaxEdges)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var left = await session.ResolveAsync(leftId, deadline);
            if (left is null)
                return Results.NotFound();

            var right = leftId == rightId ? left : await session.ResolveAsync(rightId, deadline);
            if (right is null)
                return Results.NotFound();

            // Each inspected edge can introduce a distinct node, including when there are no matches.
            var budget = Math.Min(maxEdges ?? MaxEdges, MaxNodes - (left.Id == right.Id ? 1 : 2));
            var leftSize = budget / 2;
            var leftEdges = await session.NeighborsAsync(left.Id, filter, 0, leftSize + 1, deadline);
            if (leftEdges.Count == 0)
                return Page([], isTruncated: false);

            var rightSize = budget - Math.Min(leftEdges.Count, leftSize);
            var rightEdges = left.Id == right.Id && leftSize == rightSize ? leftEdges :
                await session.NeighborsAsync(right.Id, filter, 0, rightSize + 1, deadline);
            if (rightEdges.Count == 0)
                return Page([], isTruncated: false);

            if (leftEdges.Count > leftSize && rightEdges.Count < rightSize)
            {
                leftSize = budget - rightEdges.Count;
                var additional = await session.NeighborsAsync(left.Id, filter, leftEdges[^1].EdgeId,
                    leftSize + 1 - leftEdges.Count, deadline);
                leftEdges = [.. leftEdges, .. additional];
            }

            var common = new List<CommonNeighbor>();
            var room = MaxNodes - (left.Id == right.Id ? 1 : 2);
            var truncated = leftEdges.Count > leftSize || rightEdges.Count > rightSize;
            var rightByNeighbor = rightEdges.Take(rightSize).ToLookup(edge => Other(edge, right.Id).Id);
            foreach (var group in leftEdges.Take(leftSize).GroupBy(edge => Other(edge, left.Id)))
            {
                var neighbor = group.Key;
                if (neighbor.Id == left.Id || neighbor.Id == right.Id || !rightByNeighbor.Contains(neighbor.Id))
                    continue;
                if (common.Count == room)
                {
                    truncated = true;
                    break;
                }

                common.Add(new(neighbor, group.ToArray(), rightByNeighbor[neighbor.Id].ToArray()));
            }

            return Page(common, truncated);

            IResult Page(IReadOnlyList<CommonNeighbor> items, bool isTruncated) => Results.Ok(new
            {
                leftId,
                rightId,
                left,
                right,
                items,
                truncated = isTruncated
            });
        });
    }

    private static async Task<Traversal> TraverseAsync(CanonicalGraphSession session, CanonicalGraphNode root,
        Guid? target, CanonicalGraphFilter filter, TraversalLimits limits, CancellationToken token)
    {
        var nodes = new List<CanonicalGraphNode> { root };
        var edges = new List<CanonicalGraphEdge>();
        var discovered = new Dictionary<Guid, Visit> { [root.Id] = new(root, 0, null, null) };
        var edgeIds = new HashSet<long>();
        var queue = new Queue<Visit>();
        queue.Enqueue(discovered[root.Id]);

        if (target == root.Id)
            return new(nodes, edges, Found: true, Truncated: false);

        var reachedDepth = false;
        while (queue.TryDequeue(out var current))
        {
            if (current.Depth == limits.Depth)
            {
                reachedDepth = true;
                continue;
            }

            // At most the accepted edges can appear again at their other endpoint.
            var neighbors = await session.NeighborsAsync(current.Node.Id, filter, 0, limits.Edges + 1, token);
            foreach (var edge in neighbors)
            {
                if (!edgeIds.Add(edge.EdgeId))
                    continue;

                var neighbor = Other(edge, current.Node.Id);
                var isNew = !discovered.ContainsKey(neighbor.Id);
                if (edges.Count == limits.Edges || (isNew && nodes.Count == limits.Nodes))
                    return Incomplete(truncated: true);

                edges.Add(edge);
                if (!isNew)
                    continue;

                var visit = new Visit(neighbor, current.Depth + 1, current.Node.Id, edge);
                discovered.Add(neighbor.Id, visit);
                nodes.Add(neighbor);
                if (neighbor.Id == target)
                    return TracePath(visit, discovered);

                queue.Enqueue(visit);
            }
        }

        return Incomplete(truncated: reachedDepth);

        Traversal Incomplete(bool truncated) => target.HasValue
            ? new([], [], Found: false, Truncated: truncated)
            : new(nodes, edges, Found: false, Truncated: truncated);
    }

    private static Traversal TracePath(Visit last, Dictionary<Guid, Visit> discovered)
    {
        var nodes = new List<CanonicalGraphNode> { last.Node };
        var edges = new List<CanonicalGraphEdge>();
        while (last.ParentId is { } parent && last.Edge is { } edge)
        {
            edges.Add(edge);
            last = discovered[parent];
            nodes.Add(last.Node);
        }

        nodes.Reverse();
        edges.Reverse();
        return new(nodes, edges, Found: true, Truncated: false);
    }

    private static CanonicalGraphNode Other(CanonicalGraphEdge edge, Guid id) => edge.From.Id == id ? edge.To : edge.From;

    private static async Task<IResult> ReadAsync(CanonicalGraphStore store, CancellationToken token,
        Func<CanonicalGraphSession, CancellationToken, Task<IResult>> read)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ReadTimeout);
        try
        {
            IResult result;
            await using (var session = await store.OpenAsync(deadline.Token))
                result = await read(session, deadline.Token);

            deadline.Token.ThrowIfCancellationRequested();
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

        public CanonicalGraphFilter? Parse()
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

    private sealed record TraversalLimits(int Depth, int Nodes, int Edges)
    {
        public static TraversalLimits? Parse(int depth, int? nodes, int? edges) =>
            depth is < 1 or > MaxDepth || nodes is < 1 or > MaxNodes || edges is < 1 or > MaxEdges
                ? null : new(depth, nodes ?? MaxNodes, edges ?? MaxEdges);
    }

    private sealed record Visit(CanonicalGraphNode Node, int Depth, Guid? ParentId, CanonicalGraphEdge? Edge);
    private sealed record Traversal(IReadOnlyList<CanonicalGraphNode> Nodes,
        IReadOnlyList<CanonicalGraphEdge> Edges, bool Found, bool Truncated);
    private sealed record CommonNeighbor(CanonicalGraphNode Node,
        IReadOnlyList<CanonicalGraphEdge> LeftEdges, IReadOnlyList<CanonicalGraphEdge> RightEdges);
}
