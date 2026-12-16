using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static void MapDecisionReads(WebApplication app)
    {
        app.MapGet("/api/persons/{id}/decisions", (string id, CanonicalReads reads, HttpResponse response,
            CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.PersonProfileAsync(DecodeProfileId(id), token, decisionsOnly: true);
        });
        app.MapGet("/api/canonical/entities/{id:guid}/decisions", (Guid id, long? after, int? limit,
            CanonicalReads reads, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return after is < 0 || limit is < 1 or > 100
                ? Task.FromResult(Results.BadRequest())
                : reads.EntityDecisionsAsync(id, after ?? 0, limit ?? 25, token);
        });
        app.MapGet("/api/jorf/coverage", async (CanonicalReads reads, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new { items = await reads.JorfCoverageAsync(token) });
        });
    }

    private async Task<IResult> EntityDecisionsAsync(Guid id, long after, int size, CancellationToken token)
    {
        var rows = await CanonicalDirectoryReads.ReadRowsAsync<DecisionRow>(
            dataSource, EntityDecisionSql, new { id, after, limit = size + 1 }, token);
        if (rows.Count == 0)
            return Results.NotFound();

        var items = MergeDecisions(rows).ToList();
        return Results.Ok(new
        {
            items = items.Take(size),
            next = items.Count > size ? items[size - 1].EvidenceId : null
        });
    }

    // Each cursor denotes a fact. Keep its newest public proof and cite any
    // earlier proof that still supplies a field omitted from the latest reading.
    private static IEnumerable<DecisionRow> MergeDecisions(IEnumerable<DecisionRow> rows)
    {
        foreach (var group in rows.Where(row => row.EvidenceId.HasValue).GroupBy(row => row.ObservationKey))
        {
            var head = group.First();
            List<DecisionRow>? supplements = null;
            foreach (var proof in group.Skip(1))
            {
                var combined = head with
                {
                    Nor = head.Nor ?? proof.Nor,
                    SignedOn = head.SignedOn ?? proof.SignedOn,
                    EffectiveOn = head.EffectiveOn ?? proof.EffectiveOn,
                    ExtractedRoleTitle = head.ExtractedRoleTitle ?? proof.ExtractedRoleTitle,
                    GovernmentRole = head.GovernmentRole ?? proof.GovernmentRole
                };
                if (combined == head)
                    continue;
                (supplements ??= []).Add(proof);
                head = combined;
            }
            yield return head with { Supplements = supplements };
        }
    }

    private static async Task<IEnumerable<DecisionRow>> ProfileDecisionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] members, CancellationToken token) =>
        MergeDecisions(await connection.QueryAsync<DecisionRow>(new CommandDefinition(ProfileDecisionSql, new { members }, transaction,
            commandTimeout: 2, cancellationToken: token)));

    private Task<List<CoverageWindow>> JorfCoverageAsync(CancellationToken token) =>
        CanonicalDirectoryReads.ReadRowsAsync<CoverageWindow>(dataSource, """
            SELECT document_id AS DocumentId, coverage_start::text AS CoverageStart, coverage_end::text AS CoverageEnd, filename
            FROM read_model.jorf_coverage
            ORDER BY coverage_start, coverage_end, document_id
            """, new { }, token);

    private static object ProfileDecision(DecisionRow row) => new
    {
        id = row.ObservationKey,
        kind = row.DecisionKind,
        row.Title,
        row.Nor,
        row.GovernmentRole,
        row.ExtractedRoleTitle,
        row.Excerpt,
        row.ContextExcerpt,
        row.TextId,
        row.ArticleId,
        publishedAt = row.PublishedOn,
        signedAt = row.SignedOn,
        effectiveAt = row.EffectiveOn,
        sources = new[] { row }.Concat(row.Supplements ?? []).Select(DecisionSource)
    };

    private static object DecisionSource(DecisionRow row) => new
    {
        id = row.SourceReference,
        row.SourceReference,
        publicReference = true,
        row.Producer,
        dataset = row.Source,
        externalId = row.DocumentKey,
        row.ObservationKey,
        title = row.Document,
        url = row.DocumentUrl,
        version = row.DocumentVersion,
        row.License,
        row.CollectedAt,
        publishedAt = row.PublishedOn,
        row.RecordUrl,
        row.Locator,
        row.ContextLocator,
        row.ContextExcerpt,
        row.Excerpt,
        locators = row.ContextLocator is { } context && context != row.Locator ? [context, row.Locator] : (string[]?)null,
        references = row.OtherReferences,
        nature = EvidenceNature(row.AssertionKind)
    };

    private sealed record CoverageWindow(string DocumentId, string CoverageStart, string CoverageEnd, string Filename);

    private sealed record DecisionRow(long? EvidenceId, Guid SubjectId, string SubjectName, string DecisionKind,
        string TextId, string? ArticleId, string Title, string? Excerpt, string? PublishedOn, string? SignedOn,
        string? EffectiveOn, string? ContextLocator, string? ContextExcerpt, string Source, long Revision,
        string DocumentKey, string ObservationKey, string Locator, string Producer, string Document, string DocumentUrl,
        string DocumentVersion, string License, string AssertionKind, Array OtherReferences,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExtractedRoleTitle,
        string? Nor, string? GovernmentRole, string? RecordUrl, DateTime CollectedAt,
        [property: JsonIgnore] long Head, [property: JsonIgnore] long ProofOrder)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<DecisionRow>? Supplements { get; init; }
        public string SourceReference => Reference("decision", Source, Revision, ObservationKey)!;
    }

    private const string VisibleDecisions = """
        , decisions AS MATERIALIZED (
            SELECT visible.*, row_number() OVER (
                PARTITION BY visible.external_id
                ORDER BY edition.edition_order DESC NULLS LAST, visible.revision DESC, visible.observation_id DESC
            ) AS proof_order
            FROM members AS member
            JOIN read_model.projected_nominal_decision AS candidate ON candidate.subject_id = member.subject_id
            JOIN ingestion.batch AS edition ON (edition.source, edition.revision) = (candidate.source, candidate.revision)
            CROSS JOIN LATERAL (
                SELECT visible.* FROM read_model.jorf_decision AS visible
                WHERE visible.observation_id = candidate.observation_id
                  AND (member.known_person OR visible.publication_scope <> '')
                LIMIT 1
            ) AS visible
        )
        """;

    private const string DecisionFields = """
        SELECT decision.observation_id AS EvidenceId, decision.subject_id AS SubjectId, decision.subject_name AS SubjectName,
               decision.decision_kind AS DecisionKind, decision.text_id AS TextId, decision.article_id AS ArticleId,
               decision.title, decision.excerpt, decision.published_on::text AS PublishedOn, decision.signed_on::text AS SignedOn,
               decision.effective_on::text AS EffectiveOn, decision.context_locator AS ContextLocator,
               decision.context_excerpt AS ContextExcerpt, decision.source, decision.revision, document.external_id AS DocumentKey,
               decision.external_id AS ObservationKey, decision.locator, document.producer,
               document.title AS Document, document.url AS DocumentUrl, document.version AS DocumentVersion,
               document.license, proof.assertion_kind AS AssertionKind, proof.document_references AS OtherReferences,
               decision.extracted_role_title AS ExtractedRoleTitle, decision.nor, decision.government_role AS GovernmentRole,
               CASE WHEN decision.article_id ~ '^JORFARTI[0-9]{12}$'
                    THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || decision.article_id
                    WHEN decision.text_id ~ '^JORFTEXT[0-9]{12}$'
                    THEN 'https://www.legifrance.gouv.fr/jorf/id/' || decision.text_id END AS RecordUrl,
               document.collected_at AS CollectedAt, chosen.observation_id AS Head, decision.proof_order AS ProofOrder
        FROM chosen JOIN decisions AS decision ON decision.external_id = chosen.external_id
        JOIN ingestion.observation AS proof ON proof.id = decision.observation_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = decision.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (decision.source, coalesce(linked.document_id, decision.document_id))
        """;

    private const string ProfileDecisionSql = """
        WITH members AS (
            SELECT unnest(@members::uuid[]) AS subject_id, true AS known_person
        )
        """ + "\n" + VisibleDecisions + "\n" + """
        , chosen AS (
            SELECT observation_id, external_id, published_on FROM decisions WHERE proof_order = 1
            ORDER BY published_on DESC NULLS LAST, external_id LIMIT 100
        )
        """ + "\n" + DecisionFields + "\n" + """
        ORDER BY chosen.published_on DESC NULLS LAST, chosen.external_id, decision.proof_order
        """;

    private const string EntityDecisionSql = """
        WITH entity_scope AS MATERIALIZED (
            SELECT entity_id, kind FROM read_model.resolve_public_graph_node(@id)
        ), members AS (
            SELECT @id::uuid AS subject_id, EXISTS (SELECT FROM entity_scope WHERE kind = 'person') AS known_person
            UNION
            SELECT member.id, true
            FROM entity_scope AS root
            CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, 0) AS incidence
            CROSS JOIN unnest(incidence.members) AS member(id)
            WHERE root.kind = 'person'
        )
        """ + "\n" + VisibleDecisions + "\n" + """
        , chosen AS (
            SELECT observation_id, external_id FROM decisions
            WHERE proof_order = 1 AND observation_id > @after
            ORDER BY observation_id LIMIT @limit
        ), page AS (
        """ + "\n" + DecisionFields + "\n" + """
        )
        SELECT page.*
        FROM (SELECT true WHERE EXISTS (SELECT FROM entity_scope) OR EXISTS (SELECT FROM decisions)) AS found
        LEFT JOIN page ON true
        ORDER BY page.Head, page.ProofOrder
        """;
}
