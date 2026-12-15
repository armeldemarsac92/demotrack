using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalDeclaredCollaborations
{
    internal const string ProofKind = "declared-employment";

    internal static void Map(RouteGroupBuilder canonical, RouteGroupBuilder legacy)
    {
        canonical.MapGet("/entities/{id:guid}/declared-collaborations", (Guid id, long? after, int? limit,
            NpgsqlDataSource dataSource, HttpContext context, CancellationToken token) =>
            BrowseAsync(dataSource, id, null, after, limit ?? 24, null, context, token));
        canonical.MapGet("/declared-collaborations", (string? q, long? after, int? limit,
            NpgsqlDataSource dataSource, HttpContext context, CancellationToken token) =>
            BrowseAsync(dataSource, null, q, after, limit ?? 24, null, context, token));
        canonical.MapGet("/declared-collaborations/export", (string? q, string? format, long? after, int? limit,
            NpgsqlDataSource dataSource, HttpContext context, CancellationToken token) =>
            format is "csv" or "json" ? BrowseAsync(dataSource, null, q, after, limit ?? 500, format, context, token)
                : Task.FromResult(Results.BadRequest()));

        legacy.MapGet("/persons/{id}/declared-collaborations", (string id, int? page, int? pageSize,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            var number = page ?? 1;
            var size = pageSize ?? 25;
            return CanonicalAssemblyCollaborations.ValidPage(number, size)
                ? LegacyPageAsync(dataSource, id, null, number, size, token)
                : Task.FromResult(CanonicalAssemblyCollaborations.InvalidPage());
        });
    }

    private static async Task<IResult> BrowseAsync(NpgsqlDataSource dataSource, Guid? employer, string? q, long? after,
        int limit, string? format, HttpContext context, CancellationToken token)
    {
        var query = q?.Trim();
        if (after is <= 0 || limit < 1 || limit > (format is null ? 100 : 1000)
            || (employer is null && (query is null || query.Length is < 2 or > 120 || query.Contains('\0'))))
            return Results.BadRequest();

        var term = query is null ? null : ObservationNames.Normalize(query);
        if (term is { Length: < 2 })
            return Results.BadRequest();

        var (exists, matches) = await ReadAsync(dataSource, employer, null, term, after ?? 0, 0, limit, false, token);
        if (!exists)
            return Results.NotFound();

        var next = matches.More ? matches.Items[^1].Id : (long?)null;
        if (format is null)
            return Results.Ok(new { items = matches.Items, next });

        if (next is { } cursor)
            context.Response.Headers["X-Next-Cursor"] = cursor.ToString(CultureInfo.InvariantCulture);

        var criteria = new { q = query, after };
        var generatedAt = DateTimeOffset.UtcNow;
        if (format == "csv")
            return ExportCsv(matches.Items, criteria, limit, matches.More, generatedAt);

        context.Response.Headers.ContentDisposition = "attachment; filename=\"demotrack-collaborations-declarees.json\"";
        return Results.Ok(new { criteria, generatedAt, limit, items = matches.Items, next, truncated = matches.More });
    }

    private static bool IsParliamentaryKey(string key)
    {
        const string assembly = "assemblee:person:PA";
        const string senate = "senat:person:";
        return key.StartsWith(assembly, StringComparison.Ordinal) && key.Length > assembly.Length
                && key.AsSpan(assembly.Length).IndexOfAnyExceptInRange('0', '9') < 0
            || key.StartsWith(senate, StringComparison.Ordinal) && key.Length == senate.Length + 6
                && key[senate.Length..].All(char.IsAsciiLetterOrDigit);
    }

    internal static async Task<IResult> LegacyPageAsync(NpgsqlDataSource dataSource, string? id, string? query,
        int page, int pageSize, CancellationToken token)
    {
        const string prefix = "canonical:person:";
        var key = id is not null && id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        var uuid = Guid.TryParseExact(key, "D", out var guid) ? guid : (Guid?)null;
        if (key is not null && uuid is null && !IsParliamentaryKey(key))
            return Results.BadRequest(new { message = "Identifiant invalide." });

        var term = query is null ? null : ObservationNames.Normalize(query);
        var (exists, matches) = await ReadAsync(dataSource, uuid, uuid is null ? key : null, term,
            0, (page - 1) * pageSize, pageSize, true, token);
        return exists ? Results.Ok(new { items = matches.Items.Select(ToLegacy), page, pageSize, hasMore = matches.More })
            : Results.NotFound();
    }

    internal static async Task<IResult> LegacyExportAsync(NpgsqlDataSource dataSource, string query, string? format,
        CancellationToken token)
    {
        const int resultLimit = 100;
        const string scope = "declared-parliamentary-collaboration-search";
        var (_, matches) = await ReadAsync(dataSource, null, null, ObservationNames.Normalize(query),
            0, 0, resultLimit, true, token);
        var items = matches.Items.Select(ToLegacy).ToArray();
        var criteria = new { q = query, mode = "declared" };
        var generatedAt = DateTimeOffset.UtcNow;
        return format == "csv"
            ? SearchExport.DeclaredCollaborationsCsv(items, criteria, generatedAt, scope, resultLimit, matches.More)
            : Results.Ok(new { items, truncated = matches.More, criteria, generatedAt, scope, resultLimit });
    }

    private static async Task<(bool Exists, EmploymentPage Page)> ReadAsync(NpgsqlDataSource dataSource, Guid? id,
        string? sourceId, string? term, long after, int skip, int limit, bool legacy, CancellationToken token)
    {
        if (term is { Length: < 2 })
            return (true, new([], false));

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(Command("SET LOCAL jit = off", null, transaction, token));
        Guid? employer = null;
        if (id is not null || sourceId is not null)
        {
            var predicate = id is not null ? "registered.id = @id" : "registered.source_entity_id = @sourceId";
            employer = await connection.QuerySingleOrDefaultAsync<Guid?>(Command($"""
                SELECT (array_agg(DISTINCT target.entity_id))[1]
                FROM knowledge.identity AS registered
                CROSS JOIN LATERAL read_model.resolve_public_graph_node(registered.id) AS target
                WHERE registered.kind = 'person' AND target.kind = 'person' AND {predicate}
                HAVING count(DISTINCT target.entity_id) = 1
                """, new { id, sourceId }, transaction, token));
            if (employer is null)
                return (false, new([], false));
        }

        var order = legacy ? "StartedOn DESC NULLS LAST, document.collected_at DESC, activity.external_id COLLATE \"C\", ObservationId"
            : "ObservationId";
        var rows = (await connection.QueryAsync<EmploymentRow>(Command(Browse + $"\nORDER BY {order} OFFSET @skip LIMIT @limit",
            new { employer, term, after, skip, limit = limit + 1 }, transaction, token))).AsList();
        var page = rows.Take(limit).ToArray();
        var ids = page.SelectMany(ProofIds).Distinct().ToArray();
        var proofs = ids.Length == 0 ? new Dictionary<long, Proof>()
            : (await connection.QueryAsync<Proof>(Command(ReadProofs,
                new { ids }, transaction, token))).ToDictionary(proof => proof.EvidenceId);
        var items = page.Select(row => new Employment(row.ObservationId, row.Title, row.Chamber, row.StartedOn,
            row.StartedPrecision, row.EndedOn, row.EndedPrecision,
            new Person(row.EmployeeId, row.EmployeeName, $"canonical:person:{row.EmployeeKey}"),
            new Person(row.EmployerId, row.EmployerName, row.EmployerKey), row.DeclarationUrl, row.FiledAt,
            row.DeclarationKey, row.DeclarationVersion, row.DeclaredRetained,
            ProofIds(row).Select(proofId => proofs[proofId]).ToArray())).ToArray();
        return (true, new(items, rows.Count > limit));
    }

    private static long[] ProofIds(EmploymentRow row) =>
        [row.ObservationId, row.EmployerObservationId, row.EmployerPositionObservationId];

    private static Dictionary<string, object?> ToLegacy(Employment item) => new()
    {
        ["id"] = item.Evidence[0].ObservationKey,
        ["title"] = item.Title,
        ["status"] = "declared",
        ["sector"] = null,
        ["kind"] = "professional",
        ["relationType"] = "declared-parliamentary-collaboration",
        ["startDate"] = item.StartedOn,
        ["startPrecision"] = item.StartedPrecision,
        ["endDate"] = item.EndedOn,
        ["endPrecision"] = item.EndedPrecision,
        ["dateConflict"] = false,
        ["observedAt"] = item.Evidence[0].CollectedAt.ToString("O", CultureInfo.InvariantCulture),
        ["organization"] = null,
        ["person"] = LegacyPerson(item.Employee),
        ["employer"] = LegacyPerson(item.Employer),
        ["sourceReference"] = item.Evidence[0].SourceReference,
        ["sources"] = item.Evidence.Select(proof => new Dictionary<string, object?>
        {
            ["id"] = proof.SourceReference,
            ["publicReference"] = true,
            ["producer"] = proof.Producer,
            ["dataset"] = proof.Document,
            ["title"] = proof.Document,
            ["externalId"] = proof.AssertionKind == "declaration" ? item.DeclarationKey : proof.RecordKey,
            ["url"] = proof.DocumentUrl,
            ["recordUrl"] = proof.AssertionKind == "declaration" ? item.DeclarationUrl : null,
            ["version"] = proof.AssertionKind == "declaration" ? item.DeclarationVersion : proof.DocumentVersion,
            ["filedAt"] = proof.AssertionKind == "declaration" ? item.FiledAt : null,
            ["declaredStartDatePrecision"] = proof.AssertionKind == "declaration" ? item.StartedPrecision : null,
            ["declaredEndDatePrecision"] = proof.AssertionKind == "declaration" ? item.EndedPrecision : null,
            ["declaredRetained"] = proof.AssertionKind == "declaration" ? item.DeclaredRetained : null,
            ["connector"] = proof.Source,
            ["license"] = proof.License,
            ["sha256"] = proof.Sha256,
            ["imported"] = true,
            ["collectedAt"] = proof.CollectedAt.ToString("O", CultureInfo.InvariantCulture),
            ["publishedAt"] = proof.PublishedOn,
            ["updatedAt"] = proof.UpdatedAt,
            ["locator"] = proof.Locator,
            ["references"] = proof.OtherReferences,
            ["nature"] = proof.AssertionKind == "official_record" ? "parliamentary-record" : CanonicalReads.EvidenceNature(proof.AssertionKind)
        }).ToArray()
    };

    private static Dictionary<string, object?> LegacyPerson(Person person) => new()
    {
        ["id"] = person.SourceKey,
        ["name"] = person.Name,
        ["kind"] = person.Kind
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

    private static CommandDefinition Command(string sql, object? args, NpgsqlTransaction transaction, CancellationToken token) =>
        new(sql, args, transaction, commandTimeout: 5, cancellationToken: token);

    private const string Browse = """
        WITH members AS MATERIALIZED (
            SELECT unnest(incidence.members) AS id
            FROM read_model.graph_incidence(@employer::uuid, 'person', 0) AS incidence
        ), selected AS MATERIALIZED (
            SELECT job.*,
                   CASE WHEN EXISTS (SELECT FROM read_model.directory_alias_candidate WHERE alias_id = job.person_id)
                        THEN read_model.directory_visible_anchor(job.person_id) ELSE job.person_id END AS employee,
                   CASE WHEN EXISTS (SELECT FROM read_model.directory_alias_candidate WHERE alias_id = job.employer_person_id)
                        THEN read_model.directory_visible_anchor(job.employer_person_id) ELSE job.employer_person_id END AS employer
            FROM read_model.declared_parliamentary_employment job
            WHERE job.observation_id > @after
              AND (@employer::uuid IS NULL OR job.employer_person_id IN (SELECT id FROM members))
        )
        SELECT employment.observation_id AS ObservationId, detail.title, employment.chamber,
               CASE employment.started_precision
                   WHEN 'year' THEN to_char(employment.started_on, 'YYYY')
                   WHEN 'month' THEN to_char(employment.started_on, 'YYYY-MM')
                   WHEN 'second' THEN employment.started_on::text || 'T' || right(detail.effective_from_raw, 8)
                   ELSE employment.started_on::text END AS StartedOn,
               employment.started_precision AS StartedPrecision,
               CASE employment.ended_precision
                   WHEN 'year' THEN to_char(employment.ended_on, 'YYYY')
                   WHEN 'month' THEN to_char(employment.ended_on, 'YYYY-MM')
                   WHEN 'second' THEN employment.ended_on::text || 'T' || right(detail.effective_to_raw, 8)
                   ELSE employment.ended_on::text END AS EndedOn,
               employment.ended_precision AS EndedPrecision,
               worker.entity_id AS EmployeeId, worker.display_name AS EmployeeName, worker.source_entity_id AS EmployeeKey,
               elected.entity_id AS EmployerId, elected.display_name AS EmployerName, elected_mention.source_entity_id AS EmployerKey,
               employment.employer_observation_id AS EmployerObservationId,
               employment.employer_position_observation_id AS EmployerPositionObservationId,
               read_model.declaration_url(filing.provider_id, filing.provider_version) AS DeclarationUrl,
               filing.filed_value AS FiledAt, filing.provider_id AS DeclarationKey,
               filing.provider_version AS DeclarationVersion, detail.declared_retained AS DeclaredRetained
        FROM selected AS employment
        JOIN ingestion.position_observation AS detail ON detail.observation_id = employment.observation_id
        JOIN ingestion.observation AS activity ON activity.id = employment.observation_id
        JOIN ingestion.batch AS batch ON batch.id = activity.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = activity.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        JOIN ingestion.declaration_observation AS filing ON filing.observation_id = employment.declaration_observation_id
        JOIN ingestion.person_observation AS worker_mention ON worker_mention.observation_id = employment.person_observation_id
        JOIN ingestion.person_observation AS elected_mention ON elected_mention.observation_id = employment.employer_observation_id
        CROSS JOIN LATERAL (
            SELECT person.* FROM read_model.identity person
            JOIN knowledge.published_revision active USING (source, revision)
            WHERE person.entity_id = employment.employee AND active.visible LIMIT 1
        ) AS worker
        CROSS JOIN LATERAL (
            SELECT person.* FROM read_model.identity person
            JOIN knowledge.published_revision active USING (source, revision)
            WHERE person.entity_id = employment.employer AND active.visible LIMIT 1
        ) AS elected
        WHERE (@employer::uuid IS NULL OR elected.entity_id = @employer)
          AND worker.kind = 'person' AND elected.kind = 'person' AND worker.entity_id <> elected.entity_id
          AND (@term::text IS NULL OR strpos(worker_mention.normalized_name, @term) > 0 OR strpos(elected_mention.normalized_name, @term) > 0
               OR strpos(worker.normalized_name, @term) > 0 OR strpos(elected.normalized_name, @term) > 0)
        """;

    private const string ReadProofs = """
        SELECT proof.id AS EvidenceId, batch.source, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.version AS DocumentVersion, document.license, proof.document_references AS OtherReferences,
               document.external_id AS DocumentKey, batch.revision, proof.source_record_id AS RecordKey, document.sha256, document.collected_at AS CollectedAt,
               document.published_on::text AS PublishedOn, document.provider_updated_at AS UpdatedAt
        FROM unnest(@ids::bigint[]) AS requested(id)
        CROSS JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = requested.id LIMIT 1) AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        """;

    private sealed record EmploymentRow(long ObservationId, string Title, string Chamber, string? StartedOn,
        string? StartedPrecision, string? EndedOn, string? EndedPrecision, Guid EmployeeId, string EmployeeName,
        string EmployeeKey, Guid EmployerId, string EmployerName, string EmployerKey, long EmployerObservationId,
        long EmployerPositionObservationId, string? DeclarationUrl, string? FiledAt, string DeclarationKey,
        string DeclarationVersion, bool? DeclaredRetained);

    private sealed record EmploymentPage(Employment[] Items, bool More);

    private sealed record Employment(long Id, string Title, string Chamber, string? StartedOn, string? StartedPrecision,
        string? EndedOn, string? EndedPrecision, Person Employee, Person Employer,
        string? DeclarationUrl, string? FiledAt, string DeclarationKey, string DeclarationVersion, bool? DeclaredRetained, Proof[] Evidence);

    private sealed record Person(Guid Id, string Name, [property: JsonIgnore] string SourceKey)
    {
        public string Kind => "person";
    }

    private sealed record Proof(long EvidenceId, string Source, string AssertionKind, string ObservationKey, string Locator,
        string Producer, string Document, string DocumentUrl, string DocumentVersion, string License, Array OtherReferences,
        string DocumentKey, long Revision, [property: JsonIgnore] string RecordKey, string Sha256,
        DateTime CollectedAt, string? PublishedOn, DateTime? UpdatedAt)
    {
        public string? SourceReference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);
    }
}
