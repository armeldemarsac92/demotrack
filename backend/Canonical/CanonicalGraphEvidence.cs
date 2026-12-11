using System.Globalization;
using System.Text.Json.Serialization;

namespace Demotrack.Canonical;

internal static class CanonicalGraphEvidence
{
    private static readonly CanonicalGraphFilter AllDirections = new("both", null, null, null, null);

    internal static async Task<IResult> ReadAsync(CanonicalGraphSession session, long edgeId, Guid? rootId,
        string? after, int? limit, CancellationToken token)
    {
        if (edgeId < 1 || limit is < 1 or > 100 || !Cursor.TryParse(after, out var cursor))
            return Results.BadRequest();

        IReadOnlyList<CanonicalGraphNode> roots;
        if (rootId is { } requestedId)
        {
            var root = await session.ResolveAsync(requestedId, token);
            if (root is null)
                return Results.NotFound();

            roots = [root];
        }
        else
        {
            roots = await session.FindEdgeRootsAsync(edgeId, token);
        }

        foreach (var root in roots)
        {
            var edge = await session.ReadEvidencePageAsync(root, AllDirections, edgeId, cursor.IsNotice, cursor.Id,
                limit ?? 25, token);
            if (edge is { Proof.EvidenceId: > 0 })
                return Results.Ok(Page(edge, limit ?? 25));
        }

        return Results.NotFound();
    }

    private static EvidencePage Page(CanonicalGraphEdge edge, int size)
    {
        var proofs = edge.CorroboratingProofs.OrderBy(item => item.Proof.EvidenceId).Take(size).ToArray();
        var notices = edge.CorporateMandateNotices?.Take(size - proofs.Length).ToArray();
        string? next = null;
        if (edge.CorroboratingProofs.Count + (edge.CorporateMandateNotices?.Length ?? 0) > size)
        {
            next = notices is { Length: > 0 }
                ? new Cursor(true, notices[^1].DocumentId).ToString()
                : new Cursor(false, proofs[^1].Proof.EvidenceId).ToString();
        }

        return new(edge.EdgeId, edge.Proof, proofs, notices, next);
    }

    private sealed record EvidencePage(long EdgeId, CanonicalGraphProof Proof,
        CanonicalGraphCorroboration[] CorroboratingProofs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        CanonicalBodaccReads.NoticeProof[]? CorporateMandateNotices, string? Next);

    private readonly record struct Cursor(bool IsNotice, long Id)
    {
        private const string ProofPrefix = "proof:";
        private const string NoticePrefix = "notice:";

        public static bool TryParse(string? value, out Cursor cursor)
        {
            cursor = default;
            if (value is null)
                return true;

            var isNotice = value.StartsWith(NoticePrefix, StringComparison.Ordinal);
            if (!isNotice && !value.StartsWith(ProofPrefix, StringComparison.Ordinal))
                return false;

            var digits = value.AsSpan(isNotice ? NoticePrefix.Length : ProofPrefix.Length);
            if (digits.Length is < 1 or > 19 || digits.IndexOfAnyExceptInRange('0', '9') >= 0 ||
                !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
                return false;

            cursor = new(isNotice, id);
            return true;
        }

        public override string ToString() =>
            (IsNotice ? NoticePrefix : ProofPrefix) + Id.ToString(CultureInfo.InvariantCulture);
    }

    // Candidate endpoints only. The shared adjacency selection still decides whether the edge is public at each root.
    internal const string FindEdgeRootsSql = """
        WITH endpoints AS (
            SELECT edge.from_id, edge.to_id
            FROM read_model.graph_edge AS edge WHERE edge.edge_id = @edgeId
            UNION ALL
            SELECT edge.from_id, edge.to_id
            FROM read_model.declared_employment_graph_edge AS edge WHERE edge.edge_id = @edgeId
            UNION ALL
            SELECT edge.from_id, edge.to_id
            FROM read_model.organization_legal_graph_edge AS edge WHERE edge.edge_id = @edgeId
            UNION ALL
            SELECT edge.from_id, edge.to_id
            FROM read_model.corporate_mandate_graph_edge AS edge WHERE edge.edge_id = @edgeId
        ), candidate_ids AS (
            SELECT endpoint.id, endpoint.priority
            FROM endpoints
            CROSS JOIN LATERAL (VALUES (endpoints.from_id, 0), (endpoints.to_id, 1)) AS endpoint(id, priority)
            UNION ALL
            SELECT pair.organization_anchor_id, 2
            FROM knowledge.graph_documentary_position_pair AS pair WHERE pair.primary_edge_id = @edgeId
            UNION ALL
            SELECT pair.organization_alias_id, 2
            FROM knowledge.dated_official_position_fact AS pair WHERE pair.primary_edge_id = @edgeId
        )
        SELECT root.entity_id AS Id, root.kind, root.display_name AS Name
        FROM (SELECT id, min(priority) AS priority FROM candidate_ids GROUP BY id) AS candidate
        CROSS JOIN LATERAL read_model.resolve_public_graph_node(candidate.id) AS root
        GROUP BY root.entity_id, root.kind, root.display_name
        ORDER BY min(candidate.priority), root.entity_id
        """;
}
