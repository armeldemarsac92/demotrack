using System.Globalization;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalAssemblyCollaborations
{
    internal static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        canonical.MapGet("/entities/{id:guid}/collaborations", async (Guid id, long? after, int? limit, int? page,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (after is < 0 || !ValidPage(page ?? 1, limit ?? 25) || (after.HasValue && page.HasValue))
                return Results.BadRequest();

            var size = limit ?? 25;
            var (_, rows) = await ReadAsync(dataSource, id, null, null, after ?? 0, ((page ?? 1) - 1) * size,
                size + 1, true, token);
            return Results.Ok(new
            {
                items = rows.Take(size).Select(ToCanonicalDetail),
                next = rows.Length > size ? rows[size - 1].EvidenceId : null
            });
        });
        MapSearch(canonical, legacy: false);

        var legacy = app.MapGroup("/api");
        legacy.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        legacy.MapGet("/persons/{id}/collaborations", async (string id, int? page, int? pageSize,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!ValidPersonId(id))
                return Results.BadRequest(new { message = "Identifiant invalide." });

            var number = page ?? 1;
            var size = pageSize ?? 25;
            if (!ValidPage(number, size))
                return InvalidPage();

            var uuid = Guid.TryParse(id, out var guid) ? guid : (Guid?)null;
            const string prefix = "canonical:person:";
            var sourceId = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
            var (exists, rows) = await ReadAsync(dataSource, uuid, sourceId, null, 0, (number - 1) * size, size + 1,
                false, token);
            return exists ? Page(rows, number, size, legacy: true) : Results.NotFound();
        });
        MapSearch(legacy, legacy: true);
        CanonicalDeclaredCollaborations.Map(canonical, legacy);
    }

    private static void MapSearch(RouteGroupBuilder routes, bool legacy)
    {
        routes.MapGet("/collaborations", async (string? q, string? mode, int? page, int? pageSize,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (InvalidSearch(query, mode, legacy) is { } invalid)
                return invalid;

            var number = page ?? 1;
            var size = pageSize ?? 25;
            if (!ValidPage(number, size))
                return InvalidPage();

            if (mode == "declared")
                return await CanonicalDeclaredCollaborations.LegacyPageAsync(dataSource, null, query, number, size, token);

            var (_, rows) = await ReadAsync(dataSource, null, null, query, 0, (number - 1) * size, size + 1, false, token);
            return Page(rows, number, size, legacy);
        });
        routes.MapGet("/collaborations/export", async (string? q, string? mode, string? format,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (InvalidSearch(query, mode, legacy) is { } invalid)
                return invalid;
            if (format is not (null or "json" or "csv"))
                return Results.BadRequest(new { message = "Format d’export invalide." });

            if (mode == "declared")
                return await CanonicalDeclaredCollaborations.LegacyExportAsync(dataSource, query, format, token);

            const int resultLimit = 100;
            const string scope = "assemblee-collaboration-search";
            var (_, rows) = await ReadAsync(dataSource, null, null, query, 0, 0, resultLimit + 1, false, token);
            var items = rows.Take(resultLimit).Select(row => ToSearchResult(row, legacy)).ToArray();
            var truncated = rows.Length > resultLimit;
            var criteria = new { q = query };
            var generatedAt = DateTimeOffset.UtcNow;
            return format == "csv"
                ? SearchExport.CollaborationsCsv(items, criteria, generatedAt, scope, resultLimit, truncated)
                : Results.Ok(new { items, truncated, criteria, generatedAt, scope, resultLimit });
        });
    }

    private static string SearchTerm(string? query) => query?.Trim().ToLowerInvariant() ?? "";

    private static IResult? InvalidSearch(string query, string? mode, bool legacy)
    {
        if (query.Length is < 2 or > 120 || query.Contains('\0'))
            return Results.BadRequest(new { message = "Indiquez un nom de 2 à 120 caractères." });

        return mode is null || (legacy && mode == "declared") ? null
            : Results.BadRequest(new { message = "Mode de recherche invalide." });
    }

    private static bool ValidPersonId(string id) => id.Length is >= 1 and <= 128 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or ' ');

    internal static bool ValidPage(int page, int size) => page is >= 1 and <= 2000 && size is >= 1 and <= 100;
    internal static IResult InvalidPage() => Results.BadRequest(new { message = "Pagination invalide." });

    private static IResult Page(Collaboration[] rows, int page, int pageSize, bool legacy) => Results.Ok(new
    {
        items = rows.Take(pageSize).Select(row => ToSearchResult(row, legacy)),
        page,
        pageSize,
        hasMore = rows.Length > pageSize
    });

    private static string PersonScope(bool bySource) => """
        WITH person AS MATERIALIZED (
            SELECT (array_agg(DISTINCT target.entity_id))[1] AS entity_id
            FROM knowledge.identity AS registered
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(registered.id) AS target
            WHERE registered.kind = 'person' AND target.kind = 'person' AND
        """ + (bySource ? " registered.source_entity_id = @sourceId " : " registered.id = @id ") + """

            HAVING count(DISTINCT target.entity_id) = 1
        ), employers AS MATERIALIZED (
            SELECT DISTINCT unnest(incidence.members) AS entity_id
            FROM person
            CROSS JOIN LATERAL read_model.graph_incidence(person.entity_id, 'person', 0) AS incidence
        ),
        """;

    private const string PersonRoles = """
        FROM employers AS member
        JOIN read_model.projected_position AS candidate ON candidate.employer_person_id = member.entity_id
            AND candidate.source = 'assemblee' AND candidate.observation_id > @after
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_parliamentary_collaboration AS visible
            WHERE visible.observation_id = candidate.observation_id LIMIT 1
        ) AS role
        """;

    private const string NameFilter = """
        AND (strpos(lower(mention.given_name || ' ' || mention.family_name), @query) > 0
          OR strpos(lower(mention.family_name || ' ' || mention.given_name), @query) > 0
          OR strpos(lower(deputy.display_name), @query) > 0)
        """;

    private static async Task<(bool Exists, Collaboration[] Rows)> ReadAsync(NpgsqlDataSource dataSource, Guid? id,
        string? sourceId, string? query, long after, int skip, int limit, bool orderByEvidence, CancellationToken token)
    {
        var scoped = query is null;
        var scope = scoped ? PersonScope(id is null) : "WITH";
        var roles = scoped ? PersonRoles : "FROM ingestion.public_parliamentary_collaboration AS role";
        var filter = scoped ? "" : NameFilter;
        var order = orderByEvidence ? "EvidenceId" : """
            FamilyName COLLATE "C", GivenName COLLATE "C", DeputyName COLLATE "C", Id COLLATE "C", EvidenceId
            """;
        var exists = scoped ? "EXISTS (SELECT FROM person)" : "true";

        var rows = await CanonicalDirectoryReads.ReadRowsAsync<Collaboration>(dataSource, $$"""
            {{scope}} visible AS MATERIALIZED (
                SELECT role.* {{roles}}
                WHERE role.source = 'assemblee'
            ), candidates AS (
                SELECT role.observation_id AS EvidenceId, role.person_id AS PersonId, collaborator.display_name AS PersonName,
                       mention.given_name AS GivenName, mention.family_name AS FamilyName, proof.source_record_id AS Id,
                       role.employer_person_id AS EmployerPersonId, deputy.display_name AS DeputyName,
                       deputy.source_entity_id AS DeputyKey, deputy.source_record_id AS DeputyExternalId,
                       mandate.organization_id AS OrganizationId, role.employer_position_observation_id AS EmployerPositionEvidenceId,
                       mandate.external_id AS MandateId, mandate.source_record_id AS MandateExternalId,
                       position.position_kind AS PositionKind, position.temporal_status AS TemporalStatus,
                       proof.observed_on::text AS ObservedOn, position.effective_from::text AS EffectiveFrom,
                       position.effective_to::text AS EffectiveTo, role.source, role.revision,
                       proof.external_id AS ObservationKey, proof.locator, document.producer,
                       document.title AS Document, document.url AS DocumentUrl, document.external_id AS DocumentKey,
                       document.version AS DocumentVersion, document.sha256 AS DocumentSha256, document.license,
                       document.collected_at AS CollectedAt, document.published_on::text AS PublishedAt,
                       document.provider_updated_at AS UpdatedAt
                FROM visible AS role
                JOIN read_model.projected_identity AS collaborator ON collaborator.entity_id = role.person_id
                JOIN ingestion.person_observation AS mention ON mention.observation_id = collaborator.observation_id
                JOIN read_model.projected_identity AS deputy ON deputy.entity_id = role.employer_person_id
                JOIN read_model.projected_position AS mandate ON mandate.observation_id = role.employer_position_observation_id
                JOIN ingestion.position_observation AS position ON position.observation_id = role.observation_id
                JOIN ingestion.observation AS proof ON proof.id = role.observation_id
                JOIN ingestion.document AS document ON document.id = role.document_id
                WHERE proof.assertion_kind = 'official_record'
                {{filter}}
            ), page AS (
                SELECT * FROM candidates
                ORDER BY {{order}}
                OFFSET @skip LIMIT @limit
            )
            SELECT {{exists}} AS ResourceExists, page.*
            FROM (VALUES (1)) AS scope(value) LEFT JOIN page ON true
            ORDER BY {{order}}
            """, new { id, sourceId, query, after, skip, limit }, token);
        return (rows[0].ResourceExists, rows.Where(row => row.EvidenceId.HasValue).ToArray());
    }

    private static object ToCanonicalDetail(Collaboration row) => new
    {
        row.EvidenceId,
        row.PersonId,
        row.PersonName,
        row.EmployerPersonId,
        row.OrganizationId,
        row.EmployerPositionEvidenceId,
        row.PositionKind,
        row.TemporalStatus,
        row.ObservedOn,
        row.EffectiveFrom,
        row.EffectiveTo,
        row.Source,
        row.Revision,
        row.ObservationKey,
        row.Locator,
        row.Producer,
        row.Document,
        row.DocumentUrl,
        row.DocumentKey,
        row.DocumentVersion,
        row.DocumentSha256,
        row.License,
        row.SourceReference
    };

    private static Dictionary<string, object?> ToSearchResult(Collaboration row, bool legacy)
    {
        var collectedAt = row.CollectedAt.ToString("O", CultureInfo.InvariantCulture);
        var deputyEntityId = row.EmployerPersonId.ToString();
        var evidence = new Dictionary<string, object?>
        {
            ["id"] = row.SourceReference,
            ["publicReference"] = true,
            ["producer"] = row.Producer,
            ["dataset"] = row.Document,
            ["title"] = row.Document,
            ["externalId"] = row.DocumentKey,
            ["observationKey"] = row.ObservationKey,
            ["url"] = row.DocumentUrl,
            ["version"] = row.DocumentVersion,
            ["filename"] = row.DocumentKey,
            ["license"] = row.License,
            ["sha256"] = row.DocumentSha256,
            ["connector"] = row.Source,
            ["imported"] = true,
            ["collectedAt"] = collectedAt,
            ["publishedAt"] = row.PublishedAt,
            ["updatedAt"] = row.UpdatedAt,
            ["locator"] = row.Locator,
            ["nature"] = "parliamentary-record"
        };
        return new Dictionary<string, object?>
        {
            ["id"] = row.Id,
            ["kind"] = "parliamentary-collaboration",
            ["givenName"] = row.GivenName,
            ["familyName"] = row.FamilyName,
            ["deputyId"] = legacy ? row.DeputyKey : deputyEntityId,
            ["deputyEntityId"] = deputyEntityId,
            ["deputyName"] = row.DeputyName,
            ["deputyExternalId"] = row.DeputyExternalId,
            ["mandateId"] = row.MandateId,
            ["mandateExternalId"] = row.MandateExternalId,
            ["startDate"] = row.EffectiveFrom,
            ["endDate"] = row.EffectiveTo,
            ["observedAt"] = legacy ? collectedAt : row.ObservedOn,
            ["sourceReference"] = row.SourceReference,
            ["sources"] = new[] { evidence }
        };
    }

    private sealed record Collaboration(bool ResourceExists, long? EvidenceId, Guid PersonId, string PersonName,
        string GivenName, string FamilyName, string Id, Guid EmployerPersonId, string DeputyName, string DeputyKey,
        string DeputyExternalId, Guid OrganizationId, long EmployerPositionEvidenceId, string MandateId,
        string MandateExternalId, string PositionKind, string TemporalStatus, string? ObservedOn, string? EffectiveFrom,
        string? EffectiveTo, string Source, long Revision, string ObservationKey, string Locator, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        string License, DateTime CollectedAt, string? PublishedAt, DateTime? UpdatedAt)
    {
        public string? SourceReference => CanonicalReads.Reference("position", Source, Revision, ObservationKey);
    }
}
