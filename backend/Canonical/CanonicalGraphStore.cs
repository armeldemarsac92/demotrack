using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record CanonicalGraphNode(Guid Id, string Kind, string Name);

internal sealed record CanonicalGraphFilter(
    string Direction, string? RelationshipType, string? NeighborKind, DateOnly? From, DateOnly? To);

internal sealed record CanonicalGraphReadNode(Guid Id, string Kind);

internal sealed record CanonicalGraphLink(
    Guid RootId, long EdgeId, Guid FromId, Guid ToId, string FromKind, string ToKind,
    string RelationshipType, string SummarySource);

internal interface ICanonicalGraphEdge
{
    long EdgeId { get; }
    CanonicalGraphNode From { get; }
    CanonicalGraphNode To { get; }
}

internal sealed record CanonicalGraphSummary(
    long EdgeId, CanonicalGraphNode From, CanonicalGraphNode To, string RelationshipType, CanonicalGraphDates Summary)
    : ICanonicalGraphEdge;

internal sealed record CanonicalGraphDates(
    string? Title, string? ObservedOn, string? EffectiveFrom, string? EffectiveTo,
    string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict);

internal sealed record CanonicalGraphEdge(
    long EdgeId, CanonicalGraphNode From, CanonicalGraphNode To, string RelationshipType, CanonicalGraphProof Proof,
    IReadOnlyList<CanonicalGraphCorroboration> CorroboratingProofs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CanonicalBodaccReads.NoticeProof[]? CorporateMandateNotices) : ICanonicalGraphEdge;

internal sealed record CanonicalGraphCorroboration(long EdgeId, CanonicalGraphProof Proof);

internal sealed record CanonicalGraphProof(
    long EvidenceId, string FactKind, string Source, long Revision, string? Title, string? ObservedOn,
    string? EffectiveFrom, string? EffectiveTo, string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict,
    string AssertionKind, string Locator, string ObservationKey, string Document, string DocumentKey,
    string DocumentVersion, string DocumentUrl, string DocumentSha256, string Producer, string License,
    string[] OtherReferences);

internal sealed class CanonicalGraphStore(NpgsqlDataSource dataSource)
{
    public async Task<CanonicalGraphSession> OpenAsync(CancellationToken token)
    {
        var connection = await dataSource.OpenConnectionAsync(token);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            await connection.ExecuteAsync(new CommandDefinition(
                "SET TRANSACTION READ ONLY; SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
            return new CanonicalGraphSession(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

internal sealed class CanonicalGraphSession(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public Task<CanonicalGraphNode?> ResolveAsync(Guid id, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<CanonicalGraphNode>(new CommandDefinition(
            ResolveNode, new { id }, transaction, commandTimeout: 2, cancellationToken: token));

    public async Task<IReadOnlyList<CanonicalGraphNode>> FindEdgeRootsAsync(long edgeId, CancellationToken token) =>
        (await connection.QueryAsync<CanonicalGraphNode>(new CommandDefinition(
            CanonicalGraphEvidence.FindEdgeRootsSql, new { edgeId }, transaction, commandTimeout: 2,
            cancellationToken: token))).AsList();

    public async Task<IReadOnlyList<CanonicalGraphLink>> ReadLinksAsync(
        CanonicalGraphReadNode[] roots, CanonicalGraphFilter filter, long after, int limit, long[] excludeEdgeIds,
        CancellationToken token)
    {
        if (roots.Length == 0)
            return [];

        var sql = SelectDirection(filter, OutgoingLinks, IncomingLinks, AllLinks);
        var parameters = new
        {
            RootIds = roots.Select(root => root.Id).ToArray(),
            RootKinds = roots.Select(root => root.Kind).ToArray(),
            after,
            limit,
            filter.RelationshipType,
            filter.NeighborKind,
            excludeEdgeIds,
            EdgeIds = (long[]?)null,
            FromDate = filter.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ToDate = filter.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        return (await connection.QueryAsync<CanonicalGraphLink>(new CommandDefinition(sql, parameters, transaction,
            commandTimeout: 2, cancellationToken: token))).AsList();
    }

    public async Task<IReadOnlyList<CanonicalGraphSummary>> ReadSummariesAsync(
        CanonicalGraphNode root, CanonicalGraphFilter filter, long after, int limit, CancellationToken token)
    {
        var sql = SelectDirection(filter, OutgoingSummaries, IncomingSummaries, AllSummaries);
        var rows = await connection.QueryAsync<GraphEdgeRow>(new CommandDefinition(
            sql, Selection(root, filter, after, limit, null), transaction, commandTimeout: 2, cancellationToken: token));
        return rows.Select(ToSummary).ToArray();
    }

    public async Task<IReadOnlyList<CanonicalGraphEdge>> ReadSelectedEdgesAsync(
        CanonicalGraphNode root, CanonicalGraphFilter filter, long[] edgeIds, CancellationToken token)
    {
        if (edgeIds.Length == 0)
            return [];

        var rows = await ReadProofRowsAsync(root, filter, edgeIds, null, null, token);
        return await HydrateEdgesAsync(rows, token);
    }

    public async Task<IReadOnlyList<CanonicalGraphEdge>> ReadTraversalEdgesAsync(
        IReadOnlyList<CanonicalGraphLink> links, CanonicalGraphFilter filter, CancellationToken token)
    {
        if (links.Count == 0)
            return [];

        var sql = SelectDirection(filter, OutgoingTraversalProofs, IncomingTraversalProofs, AllTraversalProofs);
        var parameters = new
        {
            RootIds = links.Select(link => link.RootId).ToArray(),
            RootKinds = links.Select(link => link.FromId == link.RootId ? link.FromKind : link.ToKind).ToArray(),
            SelectedIds = links.Select(link => link.EdgeId).ToArray(),
            limit = links.Count,
            filter.RelationshipType,
            filter.NeighborKind,
            FromDate = filter.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ToDate = filter.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        var rows = (await connection.QueryAsync<GraphEdgeRow>(new CommandDefinition(sql, parameters, transaction,
            commandTimeout: 2, cancellationToken: token))).AsList();
        return await HydrateEdgesAsync(rows, token);
    }

    public async Task<IReadOnlyList<CanonicalGraphSummary>> ReadTraversalSummariesAsync(
        IReadOnlyList<CanonicalGraphLink> links, CancellationToken token)
    {
        if (links.Count == 0)
            return [];

        // The traversal verified these edges and their canonical endpoints in this snapshot.
        var sources = links.Select(link => link.SummarySource).ToArray();
        var sql = TraversalSummaryQuery(sources.Distinct().Order(StringComparer.Ordinal));
        var rows = await connection.QueryAsync<GraphEdgeRow>(new CommandDefinition(sql, new
        {
            EdgeIds = links.Select(link => link.EdgeId).ToArray(),
            FromIds = links.Select(link => link.FromId).ToArray(),
            ToIds = links.Select(link => link.ToId).ToArray(),
            Types = links.Select(link => link.RelationshipType).ToArray(),
            sources,
        }, transaction, commandTimeout: 2, cancellationToken: token));
        return rows.Select(ToSummary).ToArray();
    }

    private async Task<IReadOnlyList<CanonicalGraphEdge>> HydrateEdgesAsync(
        IReadOnlyList<GraphEdgeRow> rows, CancellationToken token)
    {
        var mandateRows = rows.Where(row => row.MandateBatchId.HasValue).ToArray();
        var mandates = mandateRows.Length == 0 ? [] : await CanonicalBodaccReads.ReadAsync(connection,
            CanonicalBodaccReads.ForPositionBatches, new
            {
                ids = mandateRows.Select(row => row.EvidenceId).ToArray(),
                batchIds = mandateRows.Select(row => row.MandateBatchId.GetValueOrDefault()).ToArray(),
            }, transaction, token);
        var noticesByPosition = mandates.ToDictionary(mandate => mandate.PositionEvidenceId, mandate => mandate.Notices);
        return rows.GroupBy(row => row.EdgeId)
            .Select(group => ToEdge(group.First(), group.Skip(1), noticesByPosition.GetValueOrDefault(group.First().EvidenceId)))
            .ToArray();
    }

    public async Task<CanonicalGraphEdge?> ReadEvidencePageAsync(CanonicalGraphNode root, CanonicalGraphFilter filter,
        long edgeId, bool noticesOnly, long cursor, int size, CancellationToken token)
    {
        var rows = await ReadProofRowsAsync(root, filter, [edgeId], noticesOnly ? null : cursor,
            noticesOnly ? 0 : size + 1, token);
        if (rows.Count == 0)
            return null;

        var main = rows[0];
        var notices = main.MandateBatchId is { } batch && rows.Count < size + 2
            ? (await CanonicalBodaccReads.ReadAsync(connection, CanonicalBodaccReads.ForPositionBatchNoticePage,
                new { id = main.EvidenceId, batch, afterNotice = noticesOnly ? cursor : 0, limit = size + 2 - rows.Count },
                transaction, token)).SingleOrDefault()?.Notices
            : null;
        return ToEdge(main, rows.Skip(1), notices);
    }

    private async Task<IReadOnlyList<GraphEdgeRow>> ReadProofRowsAsync(CanonicalGraphNode root, CanonicalGraphFilter filter,
        long[] edgeIds, long? afterProof, int? proofLimit, CancellationToken token)
    {
        var sql = SelectDirection(filter, OutgoingNeighbors, IncomingNeighbors, AllNeighbors);
        return (await connection.QueryAsync<GraphEdgeRow>(new CommandDefinition(
            sql, Selection(root, filter, 0, edgeIds.Length, edgeIds, afterProof, proofLimit),
            transaction, commandTimeout: 2, cancellationToken: token))).AsList();
    }

    private static CanonicalGraphSummary ToSummary(GraphEdgeRow row) =>
        new(row.EdgeId, new(row.FromId, row.FromKind, row.FromName), new(row.ToId, row.ToKind, row.ToName), row.RelationshipType,
            new(row.Title, row.ObservedOn, row.EffectiveFrom, row.EffectiveTo,
                row.EffectiveFromPrecision, row.EffectiveToPrecision, row.TemporalConflict));

    private static CanonicalGraphEdge ToEdge(GraphEdgeRow main, IEnumerable<GraphEdgeRow> supports,
        CanonicalBodaccReads.NoticeProof[]? notices) =>
        new(main.EdgeId, new(main.FromId, main.FromKind, main.FromName), new(main.ToId, main.ToKind, main.ToName),
            main.RelationshipType, Proof(main),
            supports.Select(row => new CanonicalGraphCorroboration(row.ProofEdgeId, Proof(row))).ToArray(), notices);

    private static object Selection(CanonicalGraphNode root, CanonicalGraphFilter filter, long after, int limit, long[]? edgeIds,
        long? afterProof = null, int? proofLimit = null) =>
        new
        {
            id = root.Id,
            RootKind = root.Kind,
            RootName = root.Name,
            after,
            limit,
            filter.RelationshipType,
            filter.NeighborKind,
            edgeIds,
            ExcludeEdgeIds = Array.Empty<long>(),
            afterProof,
            proofLimit,
            FromDate = filter.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ToDate = filter.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };

    private static string SelectDirection(CanonicalGraphFilter filter, string outgoing, string incoming, string both) =>
        filter.Direction switch
        {
            "outgoing" => outgoing,
            "incoming" => incoming,
            _ => both,
        };

    private static CanonicalGraphProof Proof(GraphEdgeRow row) =>
        new(row.EvidenceId, row.FactKind, row.Source, row.Revision, row.Title, row.ObservedOn,
            row.EffectiveFrom, row.EffectiveTo, row.EffectiveFromPrecision, row.EffectiveToPrecision, row.TemporalConflict,
            row.AssertionKind, row.Locator, row.ObservationKey, row.Document, row.DocumentKey, row.DocumentVersion,
            row.DocumentUrl, row.DocumentSha256, row.Producer, row.License, row.OtherReferences);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await transaction.DisposeAsync();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private const string ResolveNode = """
        SELECT root.entity_id AS Id, root.kind, root.display_name AS Name
        FROM read_model.resolve_public_graph_node(@id) AS root
        """;

    internal const string OrdinaryEdgePublication = """
        AND read_model.ordinary_graph_edge_is_public(edge)
        """;

    private const string DatedPositionScope = """
        ((@RootKind = 'person' AND EXISTS (SELECT FROM members WHERE members.entity_id = pair.canonical_id)
                                AND EXISTS (SELECT FROM members WHERE members.entity_id = pair.alias_id))
         OR EXISTS (
            SELECT FROM equivalent_organizations AS organization
            WHERE organization.entity_id IN (pair.organization_anchor_id, pair.organization_alias_id)
         ))
        """;

    private static readonly string GraphPositionPublication = $$"""
        AND NOT EXISTS (
            SELECT FROM corroboration AS pair
            WHERE (pair.supporting_edge_id, pair.canonical_id) = (edge.edge_id, origin.id)
        )
        AND CASE WHEN edge.fact_kind = 'position' AND EXISTS (
            SELECT FROM read_model.current_dated_official_position_fact AS pair
            WHERE (pair.supporting_observation_id, pair.supporting_edge_id) = (edge.observation_id, edge.edge_id)
              AND {{DatedPositionScope}}
        ) THEN false ELSE read_model.ordinary_graph_edge_is_public(edge) END
        AND CASE WHEN edge.source = 'hatvp' AND edge.relationship_type = 'MANAGES' THEN NOT EXISTS (
            SELECT FROM read_model.corporate_mandate_graph_proof AS mandate
            WHERE (mandate.edge_id, mandate.claim_observation_id) = (edge.edge_id, edge.observation_id)
        ) ELSE true END
        """;

    private static string IncidentEdges(string localEnd, string otherEnd, bool outgoing, string edgeSource, bool includeDetails,
        bool ordinary = false, bool supportingOrganization = false, string summarySource = "graph_edge") => $$"""
        SELECT matched.*
        FROM {{(supportingOrganization ? "supporting_organization_positions" : "members")}}
        CROSS JOIN LATERAL (
            SELECT {{(includeDetails ? "edge.*," : "edge.edge_id,")}} origin.id AS canonical_from,
                   {{(outgoing ? "neighbor.entity_id" : "@id")}} AS canonical_to,
                   neighbor.kind AS neighbor_kind,
                   kind.value AS published_type,
                   {{(includeDetails ? "neighbor.display_name AS neighbor_name," : $"'{summarySource}' AS summary_source,")}}
                   {{(outgoing ? "true" : "false")}} AS outgoing
            FROM {{edgeSource}} AS edge
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(coalesce(
                (SELECT DISTINCT pair.organization_anchor_id FROM corroboration AS pair
                 WHERE pair.organization_alias_id = edge.{{otherEnd}}
                   AND read_model.equivalent_organization_anchor(pair.organization_alias_id) IS NULL), edge.{{otherEnd}}
            )) AS neighbor
            CROSS JOIN LATERAL (VALUES ({{(outgoing ? "@id::uuid" : "neighbor.entity_id")}})) AS origin(id)
            CROSS JOIN LATERAL (VALUES ({{(ordinary ? "read_model.public_graph_relationship_type(edge)" : "edge.relationship_type")}})) AS kind(value)
            WHERE {{(supportingOrganization ? """
                edge.edge_id = supporting_organization_positions.primary_edge_id
                AND NOT EXISTS (SELECT FROM members WHERE members.entity_id = edge.to_id)
                AND EXISTS (
                    SELECT FROM read_model.current_dated_official_position_fact AS pair
                    WHERE (pair.primary_edge_id, pair.primary_observation_id) = (edge.edge_id, edge.observation_id)
                      AND pair.organization_alias_id IN (SELECT entity_id FROM equivalent_organizations)
                )
                """ : $"edge.{localEnd} = members.entity_id")}}
              AND edge.edge_id > @after
              AND (@EdgeIds::bigint[] IS NULL OR edge.edge_id = ANY(@EdgeIds))
              AND edge.edge_id <> ALL(@ExcludeEdgeIds::bigint[])
              AND neighbor.entity_id <> @id
              AND (@RelationshipType::text IS NULL OR edge.relationship_type = @RelationshipType
                  {{(ordinary ? """
                  OR (@RelationshipType = 'MANAGES' AND edge.relationship_type = 'HOLDS_POSITION_AT'
                      AND edge.source = 'documented-transitions')
                  """ : "")}})
              AND (@RelationshipType::text IS NULL OR kind.value = @RelationshipType)
              AND (@NeighborKind::text IS NULL OR neighbor.kind = @NeighborKind)
              AND ((@FromDate::date IS NULL AND @ToDate::date IS NULL)
                   OR (coalesce(edge.effective_from, edge.effective_to, edge.observed_on) IS NOT NULL
                       AND NOT EXISTS (
                           SELECT FROM ingestion.position_observation AS dates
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
              {{(ordinary ? GraphPositionPublication :
                  "AND EXISTS (SELECT FROM ingestion.public_observation_by_id(edge.observation_id))")}}
            ORDER BY edge.edge_id LIMIT @limit
        ) AS matched
        """;

    private static string NeighborSelection(string incidentEdges) => $$"""
        WITH equivalent_organizations(entity_id) AS MATERIALIZED (
            SELECT @id::uuid WHERE @RootKind = 'organization'
            UNION ALL
            SELECT member.entity_id
            FROM read_model.equivalent_organization_members(CASE WHEN @RootKind = 'organization' THEN @id END) AS member(entity_id)
        ), corroboration AS MATERIALIZED (
            SELECT * FROM read_model.consolidated_graph_position AS pair
            WHERE NOT pair.organization_position_only
              AND ((@RootKind = 'person' AND pair.canonical_id = @id)
                   OR (@RootKind = 'organization' AND pair.organization_anchor_id = @id))
        ), members(entity_id) AS MATERIALIZED (
            SELECT @id::uuid
            UNION
            SELECT member.entity_id
            FROM read_model.public_graph_person_members(CASE WHEN @RootKind = 'person' THEN @id END) AS member(entity_id)
            UNION
            SELECT member.entity_id
            FROM read_model.lobbying_graph_legal_unit(CASE WHEN @RootKind = 'organization' THEN @id END) AS member(entity_id)
            WHERE member.entity_id IS NOT NULL
            UNION
            SELECT entity_id FROM equivalent_organizations
            UNION
            SELECT pair.organization_alias_id FROM corroboration AS pair
            WHERE pair.organization_anchor_id = @id
        ), supporting_organization_positions AS (
            SELECT DISTINCT pair.primary_edge_id
            FROM equivalent_organizations AS organization
            JOIN knowledge.dated_official_position_fact AS pair ON pair.organization_alias_id = organization.entity_id
            WHERE pair.primary_edge_id > @after AND pair.organization_anchor_id <> organization.entity_id
              AND NOT EXISTS (SELECT FROM members WHERE members.entity_id = pair.organization_anchor_id)
        ), page AS MATERIALIZED (
            SELECT DISTINCT ON (edge_id) *
            FROM ({{incidentEdges}}) AS incident
            ORDER BY edge_id, outgoing DESC, canonical_to, canonical_from
            LIMIT @limit
        )
        """;

    private static string DisplayColumns(string row) => $$"""
        {{row}}.title, {{row}}.observed_on::text AS ObservedOn,
        CASE {{row}}.effective_from_precision
            WHEN 'year' THEN to_char({{row}}.effective_from, 'YYYY')
            WHEN 'month' THEN to_char({{row}}.effective_from, 'YYYY-MM')
            WHEN 'second' THEN {{row}}.effective_from::text || 'T' || right(detail.effective_from_raw, 8)
            ELSE {{row}}.effective_from::text END AS EffectiveFrom,
        CASE {{row}}.effective_to_precision
            WHEN 'year' THEN to_char({{row}}.effective_to, 'YYYY')
            WHEN 'month' THEN to_char({{row}}.effective_to, 'YYYY-MM')
            WHEN 'second' THEN {{row}}.effective_to::text || 'T' || right(detail.effective_to_raw, 8)
            ELSE {{row}}.effective_to::text END AS EffectiveTo,
        {{row}}.effective_from_precision AS EffectiveFromPrecision, {{row}}.effective_to_precision AS EffectiveToPrecision,
        coalesce(detail.temporal_conflict, false) AS TemporalConflict
        """;

    private const string EdgeColumns = """
        page.edge_id AS EdgeId, page.canonical_from AS FromId, page.canonical_to AS ToId,
        CASE WHEN page.outgoing THEN @RootKind ELSE page.neighbor_kind END AS FromKind,
        CASE WHEN page.outgoing THEN @RootName ELSE page.neighbor_name END AS FromName,
        CASE WHEN page.outgoing THEN page.neighbor_kind ELSE @RootKind END AS ToKind,
        CASE WHEN page.outgoing THEN page.neighbor_name ELSE @RootName END AS ToName,
        page.published_type AS RelationshipType
        """;

    private static readonly string SupplementaryProofs = $$"""
        SELECT support.edge_id, support.observation_id, support.fact_kind, support.source, support.revision,
               support.title, support.observed_on, support.effective_from, support.effective_to,
               support.effective_from_precision, support.effective_to_precision,
               support.assertion_kind, support.locator, support.document_id
        FROM (
            SELECT pair.supporting_edge_id FROM corroboration AS pair
            WHERE (pair.primary_edge_id, pair.canonical_id) = (page.edge_id, page.canonical_from)
            UNION ALL
            SELECT pair.supporting_edge_id FROM read_model.current_dated_official_position_fact AS pair
            WHERE page.fact_kind = 'position'
              AND (pair.primary_edge_id, pair.primary_observation_id) = (page.edge_id, page.observation_id)
              AND {{DatedPositionScope}}
        ) AS matching_support
        JOIN read_model.graph_edge AS support ON support.edge_id = matching_support.supporting_edge_id
        UNION ALL
        SELECT page.edge_id, unit.id, unit.kind, batch.source, batch.revision,
               NULL, unit.observed_on, NULL, NULL, NULL, NULL, unit.assertion_kind, unit.locator, batch.document_id
        FROM (
            SELECT legal_unit_observation_id
            FROM knowledge.organization_legal_graph_proof AS existing
            WHERE (existing.edge_id, existing.claim_observation_id) = (page.edge_id, page.observation_id)
            UNION ALL
            SELECT mandate.legal_unit_observation_id WHERE mandate.legal_unit_observation_id IS NOT NULL
        ) AS legal_proof
        JOIN ingestion.observation AS unit ON unit.id = legal_proof.legal_unit_observation_id
        JOIN ingestion.batch AS batch ON batch.id = unit.batch_id
        """;

    private static string NeighborQuery(string incidentEdges) => NeighborSelection(incidentEdges) + "\n" + $$"""
        SELECT {{EdgeColumns}}, proof.edge_id AS ProofEdgeId, proof.precedence AS ProofPrecedence,
               proof.observation_id AS EvidenceId, proof.fact_kind AS FactKind,
               proof.source, proof.revision, {{DisplayColumns("proof")}},
               proof.assertion_kind AS AssertionKind, proof.locator, observation.external_id AS ObservationKey,
               document.title AS Document, document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.url AS DocumentUrl, document.sha256 AS DocumentSha256, document.producer, document.license,
               observation.document_references AS OtherReferences,
               CASE WHEN proof.precedence = 0 THEN mandate.mandate_batch_id END AS MandateBatchId
        FROM page
        LEFT JOIN read_model.corporate_mandate_graph_proof AS mandate
          ON (mandate.edge_id, mandate.from_id, mandate.to_id, mandate.claim_observation_id)
           = (page.edge_id, page.from_id, page.to_id, page.observation_id)
        CROSS JOIN LATERAL (
            SELECT page.edge_id, page.observation_id, page.fact_kind, page.source, page.revision, page.title, page.observed_on,
                   page.effective_from, page.effective_to, page.effective_from_precision, page.effective_to_precision,
                   page.assertion_kind, page.locator, page.document_id, 0 AS precedence
            UNION ALL (
                SELECT DISTINCT ON (support.observation_id) support.*, 1 AS precedence
                FROM ({{SupplementaryProofs}}) AS support
                WHERE support.observation_id <> page.observation_id
                  AND (@AfterProof::bigint IS NULL OR support.observation_id > @AfterProof)
                  AND EXISTS (SELECT FROM ingestion.public_observation_by_id(support.observation_id))
                ORDER BY support.observation_id, support.edge_id
                LIMIT @ProofLimit::int
            )
        ) AS proof
        CROSS JOIN LATERAL ingestion.public_observation_by_id(proof.observation_id) AS observation
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = observation.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, proof.document_id)
        LEFT JOIN ingestion.position_observation AS detail ON proof.fact_kind = 'position' AND detail.observation_id = proof.observation_id
        ORDER BY page.edge_id, proof.precedence, proof.edge_id, proof.observation_id
        """;

    private static string SummaryQuery(string incidentEdges) => NeighborSelection(incidentEdges) + "\n" + $$"""
        SELECT {{EdgeColumns}}, {{DisplayColumns("page")}}
        FROM page
        LEFT JOIN ingestion.position_observation AS detail ON page.fact_kind = 'position' AND detail.observation_id = page.observation_id
        ORDER BY page.edge_id
        """;

    private static string FrontierQuery(string incidentEdges)
    {
        var selection = NeighborSelection(incidentEdges)
            .Replace("@id", "root.id", StringComparison.Ordinal)
            .Replace("@RootKind", "root.kind", StringComparison.Ordinal);
        return $$"""
            SELECT root.id AS RootId, page.edge_id AS EdgeId, page.canonical_from AS FromId, page.canonical_to AS ToId,
                   CASE WHEN page.outgoing THEN root.kind ELSE page.neighbor_kind END AS FromKind,
                   CASE WHEN page.outgoing THEN page.neighbor_kind ELSE root.kind END AS ToKind,
                   page.published_type AS RelationshipType, page.summary_source AS SummarySource
            FROM unnest(@RootIds::uuid[], @RootKinds::text[]) WITH ORDINALITY AS root(id, kind, ordinal)
            CROSS JOIN LATERAL (
                {{selection}}
                SELECT * FROM page
            ) AS page
            ORDER BY root.ordinal, page.edge_id
            """;
    }

    private static string TraversalProofQuery(string neighborQuery)
    {
        var selection = neighborQuery
            .Replace("@id", "root.id", StringComparison.Ordinal)
            .Replace("@RootKind", "root.kind", StringComparison.Ordinal)
            .Replace("@RootName", "visible.display_name", StringComparison.Ordinal)
            .Replace("@EdgeIds", "root.edge_ids", StringComparison.Ordinal)
            .Replace("@ExcludeEdgeIds", "'{}'", StringComparison.Ordinal)
            .Replace("@after", "0", StringComparison.Ordinal)
            .Replace("@AfterProof", "NULL", StringComparison.Ordinal)
            .Replace("@ProofLimit", "NULL", StringComparison.Ordinal);
        return $$"""
            SELECT detail.*
            FROM (
                SELECT id, kind, array_agg(edge_id) AS edge_ids
                FROM unnest(@RootIds::uuid[], @RootKinds::text[], @SelectedIds::bigint[]) AS wanted(id, kind, edge_id)
                GROUP BY id, kind
            ) AS root
            CROSS JOIN LATERAL (
                SELECT actual.display_name FROM read_model.identity AS actual WHERE actual.entity_id = root.id LIMIT 1
            ) AS visible
            CROSS JOIN LATERAL (
                {{selection}}
            ) AS detail
            ORDER BY detail.EdgeId, detail.ProofPrecedence, detail.ProofEdgeId, detail.EvidenceId
            """;
    }

    private static string IncidentEdgesForDirection(string localEnd, string otherEnd, bool outgoing, bool includeDetails) =>
        IncidentEdges(localEnd, otherEnd, outgoing, "read_model.graph_edge", includeDetails, ordinary: true) + "\nUNION ALL\n" +
        IncidentEdges(localEnd, otherEnd, outgoing, $"""
            read_model.declared_graph_edges_at(
                CASE WHEN @RelationshipType::text IS NULL OR @RelationshipType = 'DECLARED_EMPLOYED_BY'
                     THEN members.entity_id END, {(outgoing ? "true" : "false")}, @after)
            """, includeDetails, summarySource: "declared_employment") + "\nUNION ALL\n" +
        IncidentEdges(localEnd, otherEnd, outgoing,
            DerivedEdgesAt("organization_legal_graph_edges_at", "'REGISTERED_UNDER', 'DECLARES_LOBBYING_CLIENT'", outgoing),
            includeDetails, summarySource: "organization_legal") + "\nUNION ALL\n" +
        IncidentEdges(localEnd, otherEnd, outgoing, DerivedEdgesAt("corporate_mandate_graph_edges_at", "'MANAGES'", outgoing),
            includeDetails);

    private static string DerivedEdgesAt(string function, string relationshipTypes, bool outgoing) => $$"""
        read_model.{{function}}(
            CASE WHEN @RelationshipType::text IS NULL OR @RelationshipType IN ({{relationshipTypes}})
                 THEN members.entity_id END,
            {{(outgoing ? "true" : "false")}}, @after, coalesce(@EdgeIds::bigint[], '{}'::bigint[]),
            coalesce(@RelationshipType::text, ''))
        """;

    private static string IncomingEdges(bool includeDetails) =>
        IncidentEdgesForDirection("to_id", "from_id", outgoing: false, includeDetails) + "\nUNION ALL\n(" +
        IncidentEdges("to_id", "from_id", outgoing: false, "read_model.graph_edge", includeDetails, ordinary: true, supportingOrganization: true) +
        "\nORDER BY supporting_organization_positions.primary_edge_id LIMIT @limit)";

    private static readonly string OutgoingEdges = IncidentEdgesForDirection("from_id", "to_id", outgoing: true, includeDetails: true);
    private static readonly string IncomingDetailedEdges = IncomingEdges(includeDetails: true);
    private static readonly string OutgoingLinkEdges = IncidentEdgesForDirection("from_id", "to_id", outgoing: true, includeDetails: false);
    private static readonly string IncomingLinkEdges = IncomingEdges(includeDetails: false);
    private static readonly string OutgoingNeighbors = NeighborQuery(OutgoingEdges);
    private static readonly string IncomingNeighbors = NeighborQuery(IncomingDetailedEdges);
    private static readonly string AllNeighbors = NeighborQuery(OutgoingEdges + "\nUNION ALL\n" + IncomingDetailedEdges);
    private static readonly string OutgoingSummaries = SummaryQuery(OutgoingEdges);
    private static readonly string IncomingSummaries = SummaryQuery(IncomingDetailedEdges);
    private static readonly string AllSummaries = SummaryQuery(OutgoingEdges + "\nUNION ALL\n" + IncomingDetailedEdges);
    private static readonly string OutgoingLinks = FrontierQuery(OutgoingLinkEdges);
    private static readonly string IncomingLinks = FrontierQuery(IncomingLinkEdges);
    private static readonly string AllLinks = FrontierQuery(OutgoingLinkEdges + "\nUNION ALL\n" + IncomingLinkEdges);
    private static readonly string OutgoingTraversalProofs = TraversalProofQuery(OutgoingNeighbors);
    private static readonly string IncomingTraversalProofs = TraversalProofQuery(IncomingNeighbors);
    private static readonly string AllTraversalProofs = TraversalProofQuery(AllNeighbors);

    private const string SummaryFields = """
        edge.fact_kind, edge.observation_id, edge.title, edge.observed_on,
        edge.effective_from, edge.effective_to, edge.effective_from_precision, edge.effective_to_precision
        """;

    // Corporate mandate links use the same summary as the stored position and a different endpoint.
    // OFFSET 0 keeps each metadata lookup bound to its selected edge before joining the other views.
    private static string TraversalSummaryQuery(IEnumerable<string> sources) => $$"""
        WITH selected AS MATERIALIZED (
            SELECT *
            FROM unnest(@EdgeIds::bigint[], @FromIds::uuid[], @ToIds::uuid[], @Types::text[], @Sources::text[])
                AS selected(edge_id, from_id, to_id, relationship_type, summary_source)
        ), endpoints AS (
            SELECT from_id AS id FROM selected
            UNION
            SELECT to_id FROM selected
        ), labels AS MATERIALIZED (
            SELECT endpoint.id, visible.kind, visible.display_name
            FROM endpoints AS endpoint
            CROSS JOIN LATERAL (
                SELECT identity.kind, identity.display_name FROM read_model.identity
                WHERE identity.entity_id = endpoint.id LIMIT 1
            ) AS visible
        )
        SELECT selected.edge_id AS EdgeId, selected.from_id AS FromId, selected.to_id AS ToId,
               origin.kind AS FromKind, origin.display_name AS FromName, destination.kind AS ToKind,
               destination.display_name AS ToName, selected.relationship_type AS RelationshipType,
               {{DisplayColumns("summary")}}
        FROM selected
        JOIN labels AS origin ON origin.id = selected.from_id
        JOIN labels AS destination ON destination.id = selected.to_id
        CROSS JOIN LATERAL (
            {{string.Join("\nUNION ALL\n", sources.Select(StoredSummaryLookup))}}
            OFFSET 0
        ) AS summary
        LEFT JOIN ingestion.position_observation AS detail ON summary.fact_kind = 'position'
            AND detail.observation_id = summary.observation_id
        """;

    private static string StoredSummaryLookup(string source)
    {
        var view = source switch
        {
            "graph_edge" => "read_model.graph_edge",
            "declared_employment" => "read_model.declared_employment_graph_edge",
            "organization_legal" => "read_model.organization_legal_graph_edge",
            _ => throw new InvalidOperationException("Unknown graph summary source."),
        };
        return $$"""
            SELECT {{SummaryFields}} FROM {{view}} AS edge
            WHERE selected.summary_source = '{{source}}' AND edge.edge_id = selected.edge_id
            """;
    }

    private sealed class GraphEdgeRow
    {
        public long EdgeId { get; set; }
        public long ProofEdgeId { get; set; }
        public Guid? MandateBatchId { get; set; }
        public Guid FromId { get; set; }
        public string FromKind { get; set; } = "";
        public string FromName { get; set; } = "";
        public Guid ToId { get; set; }
        public string ToKind { get; set; } = "";
        public string ToName { get; set; } = "";
        public string RelationshipType { get; set; } = "";
        public long EvidenceId { get; set; }
        public string FactKind { get; set; } = "";
        public string Source { get; set; } = "";
        public long Revision { get; set; }
        public string? Title { get; set; }
        public string? ObservedOn { get; set; }
        public string? EffectiveFrom { get; set; }
        public string? EffectiveTo { get; set; }
        public string? EffectiveFromPrecision { get; set; }
        public string? EffectiveToPrecision { get; set; }
        public bool TemporalConflict { get; set; }
        public string AssertionKind { get; set; } = "";
        public string Locator { get; set; } = "";
        public string ObservationKey { get; set; } = "";
        public string Document { get; set; } = "";
        public string DocumentKey { get; set; } = "";
        public string DocumentVersion { get; set; } = "";
        public string DocumentUrl { get; set; } = "";
        public string DocumentSha256 { get; set; } = "";
        public string Producer { get; set; } = "";
        public string License { get; set; } = "";
        public string[] OtherReferences { get; set; } = [];
    }
}
