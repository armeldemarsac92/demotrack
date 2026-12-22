using System.Globalization;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalGraph
{
    private static Task<IResult> EvidenceAsync(long edgeId, Guid? rootId, string? after, int? limit,
        NpgsqlDataSource dataSource, CancellationToken token)
    {
        if (edgeId < 1 || limit is < 1 or > 100 || !Cursor.TryParse(after, out var cursor))
            return Task.FromResult(Results.BadRequest());

        return ReadAsync(dataSource, token, async graph =>
        {
            var key = await graph.ProofKeyAsync(edgeId);
            if (key is null)
                return Results.NotFound();

            // Even a valid document must belong to a relation visible at this root.
            Guid[] roots = rootId is { } id ? [id] : [key.FromId, key.ToId];
            foreach (var candidate in roots)
            {
                var root = await graph.ResolveAsync(candidate);
                if (root is null)
                    continue;

                var links = await graph.LinksAsync([(root.Id, root.Kind)], new Filter("both", null, null, null, null),
                    edgeId - 1, 1, [], key);
                if (links is [{ EdgeId: var found } link] && found == edgeId)
                    return await graph.EvidencePageAsync(root, link, key, cursor, limit ?? 25);
            }

            return Results.NotFound();
        }, reusePlan: true);
    }

    private Task<ProofKey?> ProofKeyAsync(long edgeId) =>
        connection.QuerySingleOrDefaultAsync<ProofKey>(Query("""
            SELECT edge.edge_id AS EdgeId, edge.relationship_type AS RelationshipType,
                   from_id AS FromId, to_id AS ToId, observation_id AS ObservationId,
                   unit_id AS UnitId, mandate_batch_id AS MandateBatchId, edge.fact_kind = 'position' AS IsPosition
            FROM read_model.graph_proof_key(@edgeId)
            JOIN knowledge.graph_edge_key AS edge ON edge.edge_id = @edgeId
            """, new { edgeId }));

    private async Task<IResult> EvidencePageAsync(Node root, Link link, ProofKey key, Cursor cursor, int size)
    {
        long[] observations = [];
        if (key.IsPosition && !cursor.IsNotice)
        {
            var episodes = await PositionEpisodes.ForObservationsAsync(connection, transaction, [key.ObservationId], deadline, identities);
            if (episodes.TryGetValue(key.ObservationId, out var episode))
                observations = episode.Observations.Where(id => id != key.ObservationId).ToArray();
        }
        var episodeEdges = await EpisodeEdgesAsync(link, observations);
        var rows = (await connection.QueryAsync<long, Proof, Support>(Query(ProofsSql, new
        {
            link.EdgeId,
            key.ObservationId,
            key.UnitId,
            EpisodeObservations = episodeEdges.Select(edge => edge.ObservationId).ToArray(),
            EpisodeEdgeIds = episodeEdges.Select(edge => edge.EdgeId).ToArray(),
            link.FromId,
            link.ToId,
            RootId = root.Id,
            RootKind = root.Kind,
            AfterProof = cursor.Id,
            ProofLimit = cursor.IsNotice ? 0 : size + 1
        }), (edge, proof) => new Support(edge, proof), splitOn: "EvidenceId")).AsList();
        if (rows.Count == 0 || rows[0].Proof.EvidenceId != key.ObservationId)
            return Results.NotFound();

        var proofs = rows.Skip(1).Take(size).ToArray();
        CanonicalReads.BodaccNotice[]? notices = null;
        string? next = null;
        if (rows.Count > size + 1)
        {
            next = new Cursor(false, proofs[^1].Proof.EvidenceId).ToString();
        }
        else if (key.MandateBatchId is { } batch)
        {
            var remaining = size - proofs.Length;
            var documents = (await connection.QueryAsync<CanonicalReads.BodaccNotice>(Query(NoticesSql, new
            {
                batch,
                key.ObservationId,
                AfterNotice = cursor.IsNotice ? cursor.Id : 0,
                Limit = remaining + 1
            }))).AsList();
            if (documents.Count > 0)
                notices = documents.Take(remaining).ToArray();
            if (documents.Count > remaining)
                next = remaining == 0
                    ? new Cursor(false, proofs[^1].Proof.EvidenceId).ToString()
                    : new Cursor(true, documents[remaining - 1].DocumentId).ToString();
        }

        return Results.Ok(new EvidencePage(link.EdgeId, rows[0].Proof, proofs, notices, next));
    }

    private async Task<(long EdgeId, long ObservationId)[]> EpisodeEdgesAsync(Link link, long[] observations)
    {
        if (observations.Length == 0)
            return [];

        // A verified parliamentary job points to the elected employer.
        if (link.RelationshipType == "DECLARED_EMPLOYED_BY")
            return (await connection.QueryAsync<(long, long)>(Query("""
                SELECT edge_id, observation_id FROM read_model.declared_employment_graph_edge
                WHERE observation_id = ANY(@observations)
                """, new { observations }))).ToArray();

        // A government dossier alone does not identify the offices in each observation.
        var edges = (await connection.QueryAsync<(long EdgeId, long ObservationId, Guid From, Guid To)>(Query("""
            SELECT edge.edge_id, edge.observation_id, edge.from_id, edge.to_id
            FROM read_model.graph_edge edge
            WHERE edge.fact_kind = 'position' AND edge.observation_id = ANY(@observations)
              AND read_model.ordinary_graph_edge_is_public(edge)
            """, new { observations }))).ToArray();
        var endpoints = await identities.ResolveAsync(edges.SelectMany(edge => new[] { edge.From, edge.To }).Distinct().ToArray());
        return edges.Where(edge => endpoints.TryGetValue(edge.From, out var from) && from.Id == link.FromId &&
            endpoints.TryGetValue(edge.To, out var to) && to.Id == link.ToId).Select(edge => (edge.EdgeId, edge.ObservationId)).ToArray();
    }

    private sealed record ProofKey(long EdgeId, string RelationshipType, Guid FromId, Guid ToId, long ObservationId,
        long? UnitId, Guid? MandateBatchId, bool IsPosition);
    private sealed record EvidencePage(long EdgeId, Proof Proof, Support[] CorroboratingProofs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        CanonicalReads.BodaccNotice[]? CorporateMandateNotices, string? Next);

    private sealed record Support(long EdgeId, Proof Proof);
    private sealed record Proof(long EvidenceId, string FactKind, string Source, long Revision, string? Title, string? ObservedOn,
        string? EffectiveFrom, string? EffectiveTo, string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict,
        string AssertionKind, string Locator, string ObservationKey, string Document, string DocumentKey, string DocumentVersion,
        string DocumentUrl, string DocumentSha256, string Producer, string License, Array OtherReferences,
        [property: JsonIgnore] string? MandatePeriodData, [property: JsonIgnore] string? FunctionPeriodData,
        [property: JsonIgnore] string? CorrectionHistoryData)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AttestedPeriod? MandatePeriod => AttestedPeriod.FromJson(MandatePeriodData);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AttestedPeriod? FunctionPeriod => AttestedPeriod.FromJson(FunctionPeriodData);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PositionRevisionEvidence[]? CorrectionHistory => PositionRevisionEvidence.FromJson(CorrectionHistoryData);
    }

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

    private const string ProofsSql = $$"""
        WITH episode_edges(edge_id, observation_id) AS MATERIALIZED (
            SELECT * FROM unnest(@EpisodeEdgeIds::bigint[], @EpisodeObservations::bigint[])
        ), candidates AS MATERIALIZED (
            SELECT @EdgeId::bigint AS edge_id, @ObservationId::bigint AS observation_id, false AS unit, 0 AS priority
            UNION ALL (
                SELECT DISTINCT ON (support.observation_id) support.*, 1
                FROM (
                    SELECT edge_id, observation_id, false AS unit
                    FROM read_model.graph_position_supports(@EdgeId, @ObservationId, @FromId, @RootId, @RootKind)
                    UNION ALL
                    SELECT edge_id, observation_id, false AS unit FROM episode_edges
                    UNION ALL
                    SELECT edge.edge_id, edge.observation_id, false AS unit
                    FROM episode_edges member
                    CROSS JOIN LATERAL (
                        SELECT observation_id FROM read_model.secondary_document_position
                        WHERE primary_observation_id = member.observation_id OFFSET 0
                    ) secondary
                    JOIN read_model.graph_edge edge ON edge.observation_id = secondary.observation_id
                    WHERE edge.fact_kind = 'position' AND read_model.ordinary_graph_edge_is_public(edge)
                    UNION ALL
                    SELECT @EdgeId, @UnitId::bigint, true
                ) AS support
                WHERE support.observation_id <> @ObservationId AND support.observation_id > @AfterProof
                  AND EXISTS (SELECT FROM read_model.graph_proof_document WHERE id = support.observation_id)
                ORDER BY support.observation_id, support.edge_id
                LIMIT @ProofLimit
            )
        ), descriptions AS MATERIALIZED (
            SELECT * FROM read_model.graph_descriptions(ARRAY(
                SELECT DISTINCT edge_id FROM candidates WHERE NOT unit))
        )
        SELECT candidate.edge_id AS EdgeId, proof.id AS EvidenceId, coalesce(edge.fact_kind, proof.kind) AS FactKind,
               proof.source, coalesce(origin.revision, proof.revision) AS revision, edge.title,
               CASE WHEN candidate.unit THEN proof.observed_on ELSE edge.observed_on END::text AS ObservedOn,
               {{DateBounds}},
               proof.assertion_kind AS AssertionKind, proof.locator, proof.external_id AS ObservationKey,
               document.title AS Document, document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.url AS DocumentUrl, document.sha256 AS DocumentSha256, document.producer, document.license,
               read_model.position_references(proof.id, proof.document_references) AS OtherReferences,
               period.mandate_period::text AS MandatePeriodData, period.function_period::text AS FunctionPeriodData,
               CASE WHEN edge.fact_kind = 'position' THEN read_model.position_revision_evidence(proof.id)::text
               END AS CorrectionHistoryData
        FROM candidates AS candidate
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.graph_proof_document WHERE id = candidate.observation_id LIMIT 1
        ) AS proof
        JOIN ingestion.document AS document ON (document.source, document.id) = (proof.source, proof.document_id)
        LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = proof.id
        LEFT JOIN descriptions AS edge ON NOT candidate.unit
          AND (edge.edge_id, edge.observation_id) = (candidate.edge_id, proof.id)
        LEFT JOIN read_model.graph_position_time AS detail
            ON edge.fact_kind = 'position' AND detail.observation_id = proof.id
        LEFT JOIN read_model.position_period AS period
            ON edge.fact_kind = 'position' AND period.observation_id = proof.id
        ORDER BY candidate.priority, candidate.observation_id
        """;

    private const string NoticesSql = $$"""
        WITH page AS MATERIALIZED (
            SELECT DISTINCT ON (proof.document_id) proof.*
            FROM read_model.bodacc_mandate AS mandate
            JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = mandate.batch_id
            WHERE (mandate.batch_id, mandate.position_observation_id) = (@batch, @ObservationId)
              AND proof.document_id > @AfterNotice
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = proof.document_id)
            ORDER BY proof.document_id, proof.ordinal
            LIMIT @Limit
        )
        SELECT {{CanonicalReads.BodaccNoticeColumns}}
        FROM page AS proof JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY document.id
        """;
}
