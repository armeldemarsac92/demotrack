using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Les mots cherchés dans un titre, sans accent ni ponctuation, et une période en années, bornes comprises.
internal sealed record Wanted(string? Text, int? From, int? To)
{
    private const int MostWords = 10;

    internal string[] Words => [.. Names.Label(Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(MostWords)];

    // À écrire après WHERE. Le titre est une expression SQL de l'appelant, jamais du texte reçu.
    internal static string Matches(string title, string date) => $"""
        (cardinality(@words) = 0 OR (SELECT bool_and(strpos(lower(public.unaccent({title})), word) > 0) FROM unnest(@words) word))
            AND (@from::int IS NULL OR extract(year FROM {date}) >= @from) AND (@to::int IS NULL OR extract(year FROM {date}) <= @to)
        """;
}

internal sealed record CastShown(string Key, string Number, string Title, DateShown? Date, string Position, string? Note, string? Outcome, string Source, string Url, GroupShown? Group);
// Total : les votes retenus par la recherche. Items : une page de la liste.
internal sealed record VotesShown(string Name, long Total, CastShown[] Items, FileRead[] Files);

// Les votes d'une personne, du plus récent au plus ancien.
internal static class Votes
{
    private sealed record Row(long Total, Array? Documents, string? Key, string Number, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string Value, string? Status, string Source, string Url, Guid? GroupId, string? Group, Guid? Proof);

    // Les votes et les signatures que la version en ligne montre pour cette personne. Une correction ajoute une ligne : la plus récente l'emporte.
    internal static string Taken(string roles) => $"""
        SELECT DISTINCT ON (t.record_key) t.id, t.activity_id, t.role, t.value, t.document_id FROM core.participation t
        WHERE t.person_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.person_member WHERE person_id = @id)) AND t.role IN ({roles}) AND t.{Ballots.Published} ORDER BY t.record_key, t.last_seen DESC, t.id
        """;

    internal static async Task<VotesShown?> ReadAsync(NpgsqlConnection db, Guid asked, Wanted wanted, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED ({Taken($"'{ScrutinsAssemblee.Voter}'")}),
            matched AS MATERIALIZED (SELECT a.*, t.value FROM taken t JOIN core.activity a ON a.id = t.activity_id WHERE {Wanted.Matches("a.title", "a.starts_on")}),
            listed AS (SELECT * FROM matched ORDER BY starts_on DESC NULLS LAST, record_key DESC LIMIT @size OFFSET @skip)
            SELECT (SELECT count(*) FROM matched) AS total, (SELECT array_agg(DISTINCT document_id) FROM taken) AS documents, a.record_key AS key, a.details->>'numéro' AS number, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn,
                a.starts_precision AS startsPrecision, a.value, a.status, a.source, a.details->>'page' AS url, g.id AS groupId, g.name AS "group", g.proof
            FROM (SELECT 1) one LEFT JOIN listed a ON true {Ballots.GroupOn("@id", "a.starts_on")} ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, words = wanted.Words, from = wanted.From, to = wanted.To, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Total, [.. rows.Where(r => r.Key is not null).Select(r => (r, Parts: r.Value.Split(", ", 2))).Select(x =>
                new CastShown(x.r.Key!, x.r.Number, x.r.Title, x.r.StartsOn is { } on ? new(x.r.StartsRaw, on, x.r.StartsPrecision!) : null, x.Parts[0], x.Parts.ElementAtOrDefault(1), x.r.Status, x.r.Source, x.r.Url, x.r.GroupId is { } group ? new(group, x.r.Group!, x.r.Proof!.Value) : null))],
            await Amendments.FilesAsync(db, rows[0].Documents, token));
    }
}
