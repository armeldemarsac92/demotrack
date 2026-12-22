using System.Globalization;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalSharedEmployers
{
    private const int PositionLimit = 48;
    private const string ExportName = "demotrack-employeurs-communs";

    internal static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        canonical.MapGet("/shared-employers", (string? q, Guid? after, int? limit, Guid? employer, int? positionAfter, int? page,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            BrowseAsync(dataSource, q, after, limit, employer, positionAfter, page, null, null, response, token));
        canonical.MapGet("/shared-employers/export", (string? q, Guid? after, int? limit, Guid? employer, int? positionAfter, int? page,
            string? format, NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            BrowseAsync(dataSource, q, after, limit, employer, positionAfter, page, null, format ?? "json", response, token));

        app.MapGet("/api/shared-employers", (string? q, int? page, int? pageSize, NpgsqlDataSource dataSource,
            HttpResponse response, CancellationToken token) =>
            BrowseAsync(dataSource, q, null, null, null, null, page ?? 1, pageSize ?? 25, null, response, token));
        app.MapGet("/api/shared-employers/export", (string? q, string? format, NpgsqlDataSource dataSource,
            HttpResponse response, CancellationToken token) =>
            BrowseAsync(dataSource, q, null, null, null, null, 1, 100, format ?? "json", response, token));
    }

    private static async Task<IResult> BrowseAsync(NpgsqlDataSource dataSource, string? q, Guid? after, int? limit,
        Guid? employer, int? positionAfter, int? page, int? pageSize, string? format, HttpResponse response,
        CancellationToken token)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        if (response.HttpContext.Request.Query.Any(parameter => parameter.Value.Count != 1))
            return Results.BadRequest(new { message = "Chaque critère doit être fourni une seule fois." });

        var query = q?.Trim() ?? "";
        var term = ObservationNames.Normalize(query);
        if (query.Length is 1 or > 120 || query.Any(char.IsControl) || (query.Length > 0 && term.Length == 0))
            return Results.BadRequest(new { message = "Indiquez un terme de 2 à 120 caractères ou laissez la recherche vide." });
        if (format is not (null or "json" or "csv"))
            return Results.BadRequest(new { message = "Format d’export invalide." });
        if (limit is < 1 or > 100 || positionAfter is < 0 || (employer is null && positionAfter is not null)
            || (employer is not null && after is not null)
            || (page is not null && (after is not null || employer is not null))
            || page is < 1 or > 2000 || pageSize is < 1 or > 100)
            return Results.BadRequest(new { message = "Pagination invalide." });

        var legacy = pageSize.HasValue;
        var size = pageSize ?? limit ?? 24;
        var selection = new Selection(term, after, employer, positionAfter ?? 0, ((page ?? 1) - 1) * size,
            size, legacy ? int.MaxValue : PositionLimit, legacy);
        var result = await ReadAsync(dataSource, selection, token);
        if (format is null)
            return legacy ? Results.Ok(new { items = result.Items.Select(LegacyGroup), page, pageSize, hasMore = result.Next.HasValue })
                : Results.Ok(result);

        var truncated = result.Next.HasValue || result.Items.Any(group => group.PositionsTruncated);
        if (result.Next is { } next)
            response.Headers["X-Next-Cursor"] = next.ToString();
        else if (employer is not null && result.Items.FirstOrDefault()?.PositionsNext is { } nextPosition)
            response.Headers["X-Next-Cursor"] = nextPosition.ToString(CultureInfo.InvariantCulture);

        var generatedAt = DateTimeOffset.UtcNow;
        object criteria = legacy ? new { q = query } : new { q = query, after, employer, positionAfter, page };
        if (format == "csv")
            return ExportCsv(result, criteria, size, generatedAt, truncated, legacy);

        response.Headers.ContentDisposition = $"attachment; filename=\"{ExportName}.json\"";
        return legacy ? Results.Ok(new
        {
            criteria,
            generatedAt,
            scope = "shared-employer-search",
            resultLimit = size,
            items = result.Items.Select(LegacyGroup),
            truncated
        })
            : Results.Ok(new { criteria, generatedAt, limit = size, result.Items, result.Next, truncated });
    }

    private sealed record Selection(string Term, Guid? After, Guid? Employer, int PositionAfter, int Skip, int Size,
        int PositionLimit, bool Legacy);
}
