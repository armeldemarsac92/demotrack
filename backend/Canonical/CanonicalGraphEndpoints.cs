using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalGraphEndpoints
{
    private const int MaxPageSize = 100;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/graph");
        routes.MapGet("/{id:guid}/neighbors", NeighborsAsync);
        routes.MapGet("/{id:guid}/expand", ExpandAsync);
        routes.MapGet("/path", PathAsync);
        routes.MapGet("/common", CommonAsync);
        routes.MapGet("/edges/{edgeId:long}/evidence", EdgeEvidenceAsync);
    }

    private static Task<IResult> NeighborsAsync(Guid id, long? after, int? limit, string? view,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || after is < 0 || limit is < 1 or > MaxPageSize || view is not (null or "summary"))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var root = await session.ResolveAsync(id, deadline);
            if (root is null)
                return Results.NotFound();

            var size = limit ?? 25;
            if (view == "summary")
            {
                var summaries = await session.ReadSummariesAsync(root, filter, after ?? 0, size + 1, deadline);
                return Page(summaries.Take(size).ToArray(), summaries.Count > size ? summaries[size - 1].EdgeId : null);
            }

            var links = await session.ReadLinksAsync([new(root.Id, root.Kind)], filter, after ?? 0, size + 1, [], deadline);
            var edgeIds = links.Take(size).Select(link => link.EdgeId).ToArray();
            var edges = await session.ReadSelectedEdgesAsync(root, filter, edgeIds, deadline);
            return Page(edges, links.Count > size ? edgeIds[^1] : null);

            IResult Page<TEdge>(IReadOnlyList<TEdge> items, long? next) => Results.Ok(new
            {
                requestedId = id,
                root,
                items,
                next,
                truncated = next.HasValue
            });
        });
    }

    private static Task<IResult> ExpandAsync(Guid id, int? maxDepth, int? maxNodes, int? maxEdges, string? view,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        var limits = ParseLimits(maxDepth ?? 2, maxNodes, maxEdges);
        if (filter is null || limits is null || view is not (null or "summary"))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var root = await session.ResolveAsync(id, deadline);
            if (root is null)
                return Results.NotFound();

            if (view == "summary")
                return Expansion(await CanonicalGraphTraversal.ReadAsync(session, root, null, filter, limits,
                    session.ReadTraversalSummariesAsync, deadline));

            return Expansion(await CanonicalGraphTraversal.ReadAsync(session, root, null, filter, limits,
                (links, readDeadline) => session.ReadTraversalEdgesAsync(links, filter, readDeadline), deadline));

            IResult Expansion<TEdge>(CanonicalGraphTraversal.Result<TEdge> result) =>
                Results.Ok(new { requestedId = id, root, result.Nodes, result.Edges, result.Truncated });
        });
    }

    private static Task<IResult> PathAsync(Guid fromId, Guid toId, int? maxDepth, int? maxNodes, int? maxEdges, string? view,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        var limits = ParseLimits(maxDepth ?? CanonicalGraphTraversal.MaxDepth, maxNodes, maxEdges);
        if (filter is null || limits is null || view is not (null or "summary"))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var from = await session.ResolveAsync(fromId, deadline);
            if (from is null)
                return Results.NotFound();

            var to = fromId == toId ? from : await session.ResolveAsync(toId, deadline);
            if (to is null)
                return Results.NotFound();

            if (view == "summary")
                return Path(await CanonicalGraphTraversal.ReadAsync(session, from, to.Id, filter, limits,
                    session.ReadTraversalSummariesAsync, deadline));

            return Path(await CanonicalGraphTraversal.ReadAsync(session, from, to.Id, filter, limits,
                (links, readDeadline) => session.ReadTraversalEdgesAsync(links, filter, readDeadline), deadline));

            IResult Path<TEdge>(CanonicalGraphTraversal.Result<TEdge> result) =>
                Results.Ok(new { fromId, toId, from, to, result.Found, result.Nodes, result.Edges, result.Truncated });
        });
    }

    private static Task<IResult> CommonAsync(Guid leftId, Guid rightId, int? maxEdges,
        [AsParameters] GraphFilters filters, CanonicalGraphStore store, CancellationToken token)
    {
        var filter = filters.Parse();
        if (filter is null || maxEdges is < 2 or > CanonicalGraphTraversal.MaxEdges)
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(store, token, async (session, deadline) =>
        {
            var left = await session.ResolveAsync(leftId, deadline);
            if (left is null)
                return Results.NotFound();

            var right = leftId == rightId ? left : await session.ResolveAsync(rightId, deadline);
            if (right is null)
                return Results.NotFound();

            var result = await CanonicalGraphTraversal.ReadCommonAsync(
                session, left, right, filter, maxEdges ?? CanonicalGraphTraversal.MaxEdges, deadline);
            return Results.Ok(new { leftId, rightId, left, right, result.Items, result.Truncated });
        });
    }

    private static Task<IResult> EdgeEvidenceAsync(long edgeId, Guid? rootId, string? after, int? limit,
        CanonicalGraphStore store, CancellationToken token) => ReadAsync(store, token,
            (session, deadline) => CanonicalGraphEvidence.ReadAsync(session, edgeId, rootId, after, limit, deadline));

    private static CanonicalGraphTraversal.Limits? ParseLimits(int depth, int? nodes, int? edges) =>
        depth is < 1 or > CanonicalGraphTraversal.MaxDepth || nodes is < 1 or > CanonicalGraphTraversal.MaxNodes ||
        edges is < 1 or > CanonicalGraphTraversal.MaxEdges
            ? null : new(depth, nodes ?? CanonicalGraphTraversal.MaxNodes, edges ?? CanonicalGraphTraversal.MaxEdges);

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
}
