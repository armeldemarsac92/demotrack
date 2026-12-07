using System.Data;
using System.Globalization;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalDeclaredCollaborations(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/entities/{id:guid}/declared-collaborations", (Guid id, long? after, int? limit,
            CanonicalDeclaredCollaborations reads, HttpContext context, CancellationToken token) =>
            reads.BrowseAsync(id, null, after, limit ?? 24, null, context, token));
        routes.MapGet("/declared-collaborations", (string q, long? after, int? limit,
            CanonicalDeclaredCollaborations reads, HttpContext context, CancellationToken token) =>
            reads.BrowseAsync(null, q, after, limit ?? 24, null, context, token));
        routes.MapGet("/declared-collaborations/export", (string q, string format, long? after, int? limit,
            CanonicalDeclaredCollaborations reads, HttpContext context, CancellationToken token) =>
            format is "csv" or "json" ? reads.BrowseAsync(null, q, after, limit ?? 500, format, context, token)
                : Task.FromResult(Results.BadRequest()));
    }

    private async Task<IResult> BrowseAsync(Guid? employer, string? q, long? after, int limit, string? format,
        HttpContext context, CancellationToken token)
    {
        var query = q?.Trim();
        var term = query is null ? null : ObservationNames.Normalize(query);
        if (after is <= 0 || limit < 1 || limit > (format is null ? 100 : 1000)
            || (employer is null && (query?.Length is null or < 2 or > 120 || term?.Length is null or < 2)))
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (employer is { } id && !await connection.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (SELECT FROM read_model.resolve_graph_node(@id) WHERE kind = 'person')
                """, new { id }, transaction, token)))
            return Results.NotFound();

        var rows = (await connection.QueryAsync<EmploymentRow>(Command(Browse,
            new { employer, term, after = after ?? 0, limit = limit + 1 }, transaction, token))).AsList();
        var next = rows.Count > limit ? rows[limit - 1].ObservationId : (long?)null;
        var page = rows.Take(limit).ToArray();
        var proofIds = page.SelectMany(ProofIds).Distinct().ToArray();
        var proofs = proofIds.Length == 0 ? new Dictionary<long, Proof>()
            : (await connection.QueryAsync<Proof>(Command(ReadProofs,
                new { ids = proofIds }, transaction, token))).ToDictionary(proof => proof.EvidenceId);
        var items = page.Select(row => new Employment(row.ObservationId, row.Title, row.Chamber,
            DateValue(row.StartedOn, row.StartedPrecision, row.StartRaw), row.StartedPrecision,
            DateValue(row.EndedOn, row.EndedPrecision, row.EndRaw), row.EndedPrecision,
            new Person(row.EmployeeId, row.EmployeeName), new Person(row.EmployerId, row.EmployerName),
            ProofIds(row).Select(proofId => proofs[proofId]).ToArray())).ToArray();

        context.Response.Headers.CacheControl = "no-store";
        if (format is null)
            return Results.Ok(new { items, next });
        if (next is { } cursor)
            context.Response.Headers["X-Next-Cursor"] = cursor.ToString(CultureInfo.InvariantCulture);

        var criteria = new { q = query, after };
        var generatedAt = DateTimeOffset.UtcNow;
        if (format == "csv")
            return ExportCsv(items, criteria, limit, next is not null, generatedAt);

        context.Response.Headers.ContentDisposition = "attachment; filename=\"demotrack-collaborations-declarees.json\"";
        return Results.Ok(new { criteria, generatedAt, limit, items, next, truncated = next is not null });
    }

    private static long[] ProofIds(EmploymentRow row) =>
        [row.ObservationId, row.EmployerObservationId, row.EmployerPositionObservationId];

    private static string? DateValue(DateOnly? day, string? precision, string? raw) => precision switch
    {
        "year" => day?.ToString("yyyy", CultureInfo.InvariantCulture),
        "month" => day?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        "second" when day is { } date && raw is { Length: >= 8 } =>
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T" + raw[^8..],
        _ => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    };

    private static IResult ExportCsv(Employment[] items, object criteria, int limit, bool truncated, DateTimeOffset generatedAt)
    {
        string[] columns = ["position_id", "person_id", "person_name", "employer_id", "employer_name", "chamber",
            "title", "start_date", "start_precision", "end_date", "end_precision", "source", "document", "document_url",
            "document_version", "observation_key", "locator", "assertion_kind"];
        var csv = SearchExport.CreateCsv(columns);
        var metadata = SearchExport.ExportMetadata(criteria, generatedAt, "declared_public_employment", limit, truncated);
        if (items.Length == 0)
            SearchExport.WriteRow(csv, "metadata", metadata, new string?[columns.Length]);
        foreach (var row in items)
        {
            foreach (var proof in row.Evidence)
                SearchExport.WriteRow(csv, "result", metadata,
                    [row.Id.ToString(CultureInfo.InvariantCulture), row.Employee.Id.ToString(), row.Employee.Name,
                     row.Employer.Id.ToString(), row.Employer.Name, row.Chamber, row.Title, row.StartedOn, row.StartedPrecision,
                     row.EndedOn, row.EndedPrecision, proof.Source, proof.Document, proof.DocumentUrl, proof.DocumentVersion,
                     proof.ObservationKey, proof.Locator, proof.AssertionKind]);
        }
        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-collaborations-declarees.csv");
    }

    private static CommandDefinition Command(string sql, object args, NpgsqlTransaction transaction, CancellationToken token) =>
        new(sql, args, transaction, commandTimeout: 5, cancellationToken: token);

    private const string Browse = """
        WITH members AS MATERIALIZED (
            SELECT member.id FROM read_model.resolve_graph_node(@employer::uuid) AS root
            CROSS JOIN LATERAL read_model.graph_members(root.entity_id) AS member(id)
        ), selected AS MATERIALIZED (
            SELECT employment.*
            FROM read_model.declared_parliamentary_employment AS employment
            JOIN read_model.projected_identity AS worker ON worker.entity_id = employment.person_id
            JOIN read_model.projected_identity AS elected ON elected.observation_id = employment.employer_observation_id
            WHERE employment.observation_id > @after
              AND (@employer::uuid IS NULL OR employment.employer_person_id IN (SELECT id FROM members))
              AND (@term::text IS NULL OR strpos(worker.normalized_name, @term) > 0 OR strpos(elected.normalized_name, @term) > 0)
        )
        SELECT employment.observation_id AS ObservationId, detail.title, employment.chamber,
               employment.started_on AS StartedOn, employment.started_precision AS StartedPrecision, detail.effective_from_raw AS StartRaw,
               employment.ended_on AS EndedOn, employment.ended_precision AS EndedPrecision, detail.effective_to_raw AS EndRaw,
               worker.entity_id AS EmployeeId, worker.display_name AS EmployeeName,
               elected.entity_id AS EmployerId, elected.display_name AS EmployerName,
               employment.employer_observation_id AS EmployerObservationId,
               employment.employer_position_observation_id AS EmployerPositionObservationId
        FROM selected AS employment
        JOIN ingestion.position_observation AS detail ON detail.observation_id = employment.observation_id
        CROSS JOIN LATERAL read_model.resolve_graph_node(employment.person_id) AS worker
        CROSS JOIN LATERAL read_model.resolve_graph_node(employment.employer_person_id) AS elected
        WHERE worker.entity_id <> elected.entity_id
        ORDER BY employment.observation_id LIMIT @limit
        """;

    private const string ReadProofs = """
        SELECT proof.id AS EvidenceId, batch.source, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.version AS DocumentVersion, document.license, proof.document_references AS OtherReferences
        FROM unnest(@ids::bigint[]) AS requested(id)
        CROSS JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = requested.id LIMIT 1) AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        """;

    private sealed record EmploymentRow(long ObservationId, string Title, string Chamber, DateOnly? StartedOn,
        string? StartedPrecision, string? StartRaw, DateOnly? EndedOn, string? EndedPrecision, string? EndRaw,
        Guid EmployeeId, string EmployeeName, Guid EmployerId, string EmployerName, long EmployerObservationId,
        long EmployerPositionObservationId);

    private sealed record Employment(long Id, string Title, string Chamber, string? StartedOn, string? StartedPrecision,
        string? EndedOn, string? EndedPrecision, Person Employee, Person Employer, Proof[] Evidence);

    private sealed record Person(Guid Id, string Name)
    {
        public string Kind => "person";
    }

    private sealed record Proof(long EvidenceId, string Source, string AssertionKind, string ObservationKey, string Locator,
        string Producer, string Document, string DocumentUrl, string DocumentVersion, string License, Array OtherReferences);
}
