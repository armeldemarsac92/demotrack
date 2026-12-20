using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalPreventionReads
{
    public static void Map(WebApplication app, RouteGroupBuilder routes)
    {
        routes.MapGet("/prevention", (string? type, string? after, int? limit, NpgsqlDataSource dataSource, CancellationToken token) =>
            BrowseAsync(dataSource, type ?? "deports", after, limit ?? 24, token));
        app.MapGet("/api/prevention", (string? type, int? page, int? pageSize, NpgsqlDataSource dataSource, CancellationToken token) =>
            LegacyAsync(dataSource, type ?? "deports", page ?? 1, pageSize ?? 25, token));
    }

    internal static async Task<IResult> BrowseAsync(NpgsqlDataSource dataSource, string type, string? after, int limit, CancellationToken token)
    {
        if (type is not ("avis" or "deports") || limit is < 1 or > 100)
            return Results.BadRequest();
        var cursor = after is null ? null : Cursor.Read(type, after);
        if (after is not null && cursor is null)
            return Results.BadRequest();
        var items = await CanonicalPreventionRepository.ReadAsync(dataSource, type, cursor, 0, limit + 1, token);
        var next = items.Length > limit ? new Cursor(items[limit - 1].Date, items[limit - 1].Id).Encode(type) : null;
        return Results.Ok(new { items = items.Take(limit), next });
    }

    internal static async Task<IResult> LegacyAsync(NpgsqlDataSource dataSource, string type, int page, int pageSize, CancellationToken token)
    {
        if (type is not ("avis" or "deports") || page is < 1 or > 2000 || pageSize is < 1 or > 100)
            return Results.BadRequest();
        var items = await CanonicalPreventionRepository.ReadAsync(dataSource, type, null, (page - 1) * pageSize, pageSize + 1, token);
        return Results.Ok(new { items = items.Take(pageSize), page, pageSize, hasMore = items.Length > pageSize });
    }

    internal sealed record Cursor(DateOnly Date, string Id)
    {
        private const string DatePattern = "yyyy-MM-dd";
        public string Encode(string type) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(
            string.Join('/', type, Date.ToString(DatePattern, CultureInfo.InvariantCulture), Id)));

        public static Cursor? Read(string type, string value)
        {
            if (value.Length is 0 or > 512)
                return null;
            try
            {
                var parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(value)).Split('/');
                var prefix = type == "avis" ? "ethics:" : "recusals:";
                return parts.Length == 3 && parts[0] == type && parts[2].StartsWith(prefix, StringComparison.Ordinal)
                    && parts[2].All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-')
                    && DateOnly.TryParseExact(parts[1], DatePattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? new Cursor(date, parts[2]) : null;
            }
            catch (FormatException) { return null; }
        }
    }

}
