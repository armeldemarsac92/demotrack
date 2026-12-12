namespace Demotrack.Canonical;

internal static class CanonicalGraphTraversal
{
    public const int MaxDepth = 4;
    public const int MaxNodes = 256;
    public const int MaxEdges = 1000;
    private const int FrontierBatchSize = 8;
    private const int FirstPathPageSize = 32;
    private const int NextPathPageSize = 128;

    public sealed record Limits(int Depth, int Nodes, int Edges);
    public sealed record Result<TEdge>(IReadOnlyList<CanonicalGraphNode> Nodes,
        IReadOnlyList<TEdge> Edges, bool Found, bool Truncated);
    public sealed record CommonResult(IReadOnlyList<CommonNeighbor> Items, bool Truncated);
    public sealed record CommonNeighbor(CanonicalGraphNode Node,
        IReadOnlyList<CanonicalGraphEdge> LeftEdges, IReadOnlyList<CanonicalGraphEdge> RightEdges);

    private sealed record Visit(CanonicalGraphNode Node, int Depth, CanonicalGraphLink? Via);
    private sealed record Selection(IReadOnlyList<CanonicalGraphNode> Nodes,
        IReadOnlyList<CanonicalGraphLink> Links, bool Found, bool Truncated);

    public static async Task<Result<CanonicalGraphSummary>> ReadSummariesAsync(CanonicalGraphSession session,
        CanonicalGraphNode root, Guid? target, CanonicalGraphFilter filter, Limits limits, CancellationToken token)
    {
        var selection = await TraverseAsync(session, root, target, filter, limits, token);
        return new(selection.Nodes, selection.Links.Select(link => link.ToSummary()).ToArray(),
            selection.Found, selection.Truncated);
    }

    public static async Task<Result<CanonicalGraphEdge>> ReadEdgesAsync(CanonicalGraphSession session,
        CanonicalGraphNode root, Guid? target, CanonicalGraphFilter filter, Limits limits, CancellationToken token)
    {
        var selection = await TraverseAsync(session, root, target, filter, limits, token);
        var edges = (await session.ReadTraversalEdgesAsync(selection.Links, filter, token)).ToDictionary(edge => edge.EdgeId);
        var nodes = new Dictionary<Guid, CanonicalGraphNode> { [root.Id] = root };
        foreach (var link in selection.Links)
        {
            var neighbor = Other(edges[link.EdgeId], link.RootId);
            nodes.TryAdd(neighbor.Id, neighbor);
        }

        return new(selection.Nodes.Select(node => nodes[node.Id]).ToArray(),
            selection.Links.Select(link => edges[link.EdgeId]).ToArray(), selection.Found, selection.Truncated);
    }

    public static async Task<CommonResult> ReadCommonAsync(CanonicalGraphSession session, CanonicalGraphNode left,
        CanonicalGraphNode right, CanonicalGraphFilter filter, int maxEdges, CancellationToken token)
    {
        var sameRoot = left.Id == right.Id;
        // Each inspected edge can introduce a distinct node, including when there are no matches.
        var budget = Math.Min(maxEdges, MaxNodes - (sameRoot ? 1 : 2));
        var leftSize = budget / 2;
        var leftEdges = await session.ReadLinksAsync([left], filter, 0, leftSize + 1, [], token);
        if (leftEdges.Count == 0)
            return new([], Truncated: false);

        var rightSize = budget - Math.Min(leftEdges.Count, leftSize);
        var rightEdges = sameRoot && leftSize == rightSize ? leftEdges : await session.ReadLinksAsync(
            [right], filter, 0, rightSize + 1, [], token);
        if (rightEdges.Count == 0)
            return new([], Truncated: false);

        if (leftEdges.Count > leftSize && rightEdges.Count < rightSize)
        {
            leftSize = budget - rightEdges.Count;
            var additional = await session.ReadLinksAsync([left], filter, leftEdges[^1].EdgeId,
                leftSize + 1 - leftEdges.Count, [], token);
            leftEdges = [.. leftEdges, .. additional];
        }

        var truncated = leftEdges.Count > leftSize || rightEdges.Count > rightSize;
        var rightByNeighbor = rightEdges.Take(rightSize).ToLookup(edge => edge.Neighbor.Id);
        var matches = leftEdges.Take(leftSize).GroupBy(edge => edge.Neighbor.Id)
            .Where(group => group.Key != left.Id && group.Key != right.Id && rightByNeighbor.Contains(group.Key))
            .ToArray();
        if (matches.Length == 0)
            return new([], truncated);

        var leftIds = matches.SelectMany(group => group).Select(edge => edge.EdgeId);
        var rightIds = matches.SelectMany(group => rightByNeighbor[group.Key]).Select(edge => edge.EdgeId);
        var leftDetails = (await session.ReadSelectedEdgesAsync(left, filter,
            (sameRoot ? leftIds.Union(rightIds) : leftIds).ToArray(), token)).ToDictionary(edge => edge.EdgeId);
        var rightDetails = sameRoot ? leftDetails : (await session.ReadSelectedEdgesAsync(right, filter,
            rightIds.ToArray(), token)).ToDictionary(edge => edge.EdgeId);

        var items = matches.Select(group =>
        {
            var leftMatches = group.Select(edge => leftDetails[edge.EdgeId]).ToArray();
            var rightMatches = rightByNeighbor[group.Key].Select(edge => rightDetails[edge.EdgeId]).ToArray();
            return new CommonNeighbor(Other(leftMatches[0], left.Id), leftMatches, rightMatches);
        }).ToArray();
        return new(items, truncated);
    }

    private static async Task<Selection> TraverseAsync(CanonicalGraphSession session, CanonicalGraphNode root,
        Guid? target, CanonicalGraphFilter filter, Limits limits, CancellationToken token)
    {
        var nodes = new List<CanonicalGraphNode> { root };
        var links = new List<CanonicalGraphLink>();
        if (target == root.Id)
            return new(nodes, links, Found: true, Truncated: false);

        var first = new Visit(root, 0, null);
        var discovered = new Dictionary<Guid, Visit> { [root.Id] = first };
        var edgeIds = new HashSet<long>();
        var queue = new Queue<Visit>();
        queue.Enqueue(first);

        while (queue.TryPeek(out var next))
        {
            var depth = next.Depth;
            if (depth == limits.Depth)
                return Incomplete(truncated: true);

            var frontier = new List<Visit>(FrontierBatchSize);
            while (frontier.Count < FrontierBatchSize && queue.TryPeek(out next) && next.Depth == depth)
                frontier.Add(queue.Dequeue());

            // Each duplicate accepted at an earlier root in this batch has already consumed an edge slot.
            var firstPageSize = target.HasValue ? Math.Min(Remaining(), FirstPathPageSize) : Remaining();
            var neighbors = await session.ReadLinksAsync(frontier.Select(visit => visit.Node).ToArray(), filter, 0,
                firstPageSize, edgeIds.ToArray(), token);
            var neighborsByRoot = neighbors.ToLookup(edge => edge.RootId);
            foreach (var current in frontier)
            {
                IReadOnlyList<CanonicalGraphLink> page = neighborsByRoot[current.Node.Id].ToArray();
                var pageSize = firstPageSize;
                while (page.Count > 0)
                {
                    foreach (var edge in page)
                    {
                        if (!edgeIds.Add(edge.EdgeId))
                            continue;

                        var neighbor = edge.Neighbor;
                        var isNew = !discovered.ContainsKey(neighbor.Id);
                        if (links.Count == limits.Edges || (isNew && nodes.Count == limits.Nodes))
                            return Incomplete(truncated: true);

                        links.Add(edge);
                        if (!isNew)
                            continue;

                        var visit = new Visit(neighbor, current.Depth + 1, edge);
                        discovered.Add(neighbor.Id, visit);
                        nodes.Add(neighbor);
                        if (neighbor.Id == target)
                            return TracePath(visit, discovered);

                        queue.Enqueue(visit);
                    }

                    if (!target.HasValue || page.Count < pageSize)
                        break;

                    pageSize = Math.Min(Remaining(), NextPathPageSize);
                    page = await session.ReadLinksAsync([current.Node], filter, page[^1].EdgeId, pageSize,
                        edgeIds.ToArray(), token);
                }
            }
        }

        return Incomplete(truncated: false);

        int Remaining() => limits.Edges - links.Count + 1;

        Selection Incomplete(bool truncated) => target.HasValue
            ? new([], [], Found: false, Truncated: truncated)
            : new(nodes, links, Found: false, Truncated: truncated);
    }

    private static Selection TracePath(Visit last, Dictionary<Guid, Visit> discovered)
    {
        var nodes = new List<CanonicalGraphNode> { last.Node };
        var links = new List<CanonicalGraphLink>();
        while (last.Via is { } edge)
        {
            links.Add(edge);
            last = discovered[edge.RootId];
            nodes.Add(last.Node);
        }

        nodes.Reverse();
        links.Reverse();
        return new(nodes, links, Found: true, Truncated: false);
    }

    private static CanonicalGraphNode Other(CanonicalGraphEdge edge, Guid id) => edge.From.Id == id ? edge.To : edge.From;
}
