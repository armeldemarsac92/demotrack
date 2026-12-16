using Npgsql;

namespace Demotrack.Canonical;

internal static class DecisionEndpoints
{
    internal static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        app.MapGet("/api/persons/{id}/decisions", async (string id, NpgsqlDataSource dataSource, HttpResponse response,
            CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            id = CanonicalReads.DecodeProfileId(id);
            if (!CanonicalReads.ValidPersonId(id))
                return Results.BadRequest();

            var decisions = await DecisionReads.PersonAsync(dataSource, id, token);
            return decisions is null ? Results.NotFound() : Results.Ok(decisions);
        });
        canonical.MapGet("/entities/{id:guid}/decisions", async (Guid id, long? after, int? limit,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var page = await DecisionReads.PageAsync(dataSource, id, after ?? 0, limit ?? 25, token);
            return page is null ? Results.NotFound() : Results.Ok(page);
        });
        app.MapGet("/api/jorf/coverage", async (NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new { items = await DecisionRepository.CoverageAsync(dataSource, token) });
        });
    }
}
