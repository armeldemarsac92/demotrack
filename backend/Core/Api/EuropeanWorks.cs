using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

internal sealed record WorkShown(Guid Id, string Title, string? Number, string? Type, DateShown? On, string? Url, string Excerpt);
internal sealed record WorkCount(string Role, long Count);
// Roles : ce que la recherche retient, par rôle. Items : une page du rôle demandé, du plus récent au plus ancien.
internal sealed record WorksShown(string Name, string? Role, WorkCount[] Roles, WorkShown[] Items, FileRead[] Files);

// Ce qu'un eurodéputé a porté : ses rapports, ses avis, ses propositions de résolution et ses interventions en séance.
internal static class EuropeanWorks
{
    internal static readonly string[] Roles = [TextesEuropeens.Rapporteur, TextesEuropeens.Opinion, TextesEuropeens.Mover, InterventionsEuropeennes.Speaker];

    private sealed record Row(Guid Id, string Title, string? Number, string? Type, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Url, string Excerpt);

    internal static async Task<WorksShown?> ReadAsync(NpgsqlConnection db, Guid asked, string[] roles, string? role, Wanted wanted, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var taken = $"""
            WITH taken AS MATERIALIZED ({Votes.Taken(string.Join(", ", roles.Select(r => $"'{r}'")))}),
            matched AS MATERIALIZED (SELECT a.*, t.role FROM taken t JOIN core.activity a ON a.id = t.activity_id WHERE {Wanted.Matches("concat_ws(' ', a.title, a.details->>'numéro', a.details->>'{Speeches.Part}')", "a.starts_on")})
            """;
        var asking = new { id, words = wanted.Words, from = wanted.From, to = wanted.To };
        var counts = (await db.QueryAsync<(string Role, long Count, long Matched)>(new CommandDefinition(
            $"{taken} SELECT role, count(*), (SELECT count(*) FROM matched m WHERE m.role = t.role) FROM taken t GROUP BY role", asking, cancellationToken: token))).ToDictionary(c => c.Role);
        // Seuls les rôles que cette personne a tenus sont proposés. Le premier est montré d'abord.
        var held = roles.Where(counts.ContainsKey).ToArray();
        var chosen = held.Contains(role) ? role : held.FirstOrDefault();
        var rows = await db.QueryAsync<Row>(new CommandDefinition($"""
            {taken} SELECT id, title, details->>'numéro' AS number, coalesce(details->>'type', details->>'{Speeches.Part}') AS type, starts_raw AS startsRaw, starts_on AS startsOn, starts_precision AS startsPrecision, details->>'page' AS url, excerpt
            FROM matched WHERE role = @chosen ORDER BY starts_on DESC NULLS LAST, record_key DESC LIMIT @size OFFSET @skip
            """, new { id, words = wanted.Words, from = wanted.From, to = wanted.To, chosen, size, skip = (long)(page - 1) * size }, cancellationToken: token));
        var documents = await db.ExecuteScalarAsync<Array?>(new CommandDefinition($"{taken} SELECT array_agg(DISTINCT document_id) FROM taken", asking, cancellationToken: token));
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, chosen, [.. held.Select(r => new WorkCount(r, counts[r].Matched))],
            [.. rows.Select(r => new WorkShown(r.Id, r.Title, r.Number, r.Type, Reads.Date(r.StartsRaw, r.StartsOn, r.StartsPrecision), r.Url, r.Excerpt))], await Amendments.FilesAsync(db, documents, token));
    }
}
