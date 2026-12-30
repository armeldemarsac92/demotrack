using Dapper;
using Demotrack.Core.Build;
using Npgsql;

namespace Demotrack.Core.Api;

// Way : le sens. Office : le type de fonction publique. Sought : des mots des deux fonctions ou des deux organismes, et l'année où la seconde commence, ou celle du cabinet.
internal sealed record PassageFilter(string? Way, string? Office, string? Level, Wanted Sought);
// Months : le délai entre les deux, au plus quand la fin de la première n'est pas écrite. Vide quand l'ordre est inconnu.
internal sealed record PassageShown(EpisodeShown Before, EpisodeShown After, int? Months, string Level, string[] Doubts);
internal sealed record PassagesShown(long Total, long Established, long Probable, PassageShown[] Items);

// Les personnes passées du public au privé ou du privé au public, et celles qui ont exercé dans un cabinet ou auprès d'un parlementaire, et comme représentant d'intérêts.
internal static class Passages
{
    // La dernière fonction quittée, parmi celles du type demandé. Une personne qui en a quitté deux types compte pour chacun.
    private static readonly string Found = $"""
        SELECT * FROM (SELECT DISTINCT ON (p.after_id) p.*, concat_ws(' ', a.title, c.name, b.title, d.name) AS text
            FROM {Database.Live}.passage p JOIN {Database.Live}.episode a ON a.id = p.before_id JOIN {Database.Live}.episode b ON b.id = p.after_id
                LEFT JOIN {Database.Live}.org c ON c.id = a.org_id LEFT JOIN {Database.Live}.org d ON d.id = b.org_id
            WHERE p.way = @way AND (@office::text IS NULL OR p.office = @office) ORDER BY p.after_id, p.left_on DESC, p.before_id) f WHERE {Wanted.Matches("text", "since")}
        """;

    internal static async Task<PassagesShown?> ReadAsync(NpgsqlConnection db, PassageFilter filter, int page, int size, CancellationToken token)
    {
        var rows = (await db.QueryAsync<(long Established, long Probable, Guid? Before, Guid? After, int? Months, string Doubts)>(new CommandDefinition($"""
            WITH found AS MATERIALIZED ({Found}),
            listed AS (SELECT * FROM found WHERE @doubtful::boolean IS NULL OR (doubts <> '') = @doubtful ORDER BY since DESC, months, after_id LIMIT @size OFFSET @skip)
            SELECT (SELECT count(*) FROM found WHERE doubts = ''), (SELECT count(*) FROM found WHERE doubts <> ''), l.before_id, l.after_id, l.months, coalesce(l.doubts, '')
            FROM (SELECT 1) one LEFT JOIN listed l ON true ORDER BY l.since DESC, l.months, l.after_id
            """, new
        {
            way = filter.Way is Moves.ToPublic or Moves.Lobbying ? filter.Way : Moves.ToPrivate,
            office = filter.Office, doubtful = filter.Level switch { "établi" => false, "probable" => true, _ => (bool?)null },
            words = filter.Sought.Words, from = filter.Sought.From, to = filter.Sought.To, size, skip = (long)(page - 1) * size
        }, cancellationToken: token))).ToArray();
        var episodes = (await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@ids)", new { ids = rows.SelectMany(r => new[] { r.Before, r.After }).OfType<Guid>().Distinct().ToArray() }, token)).ToDictionary(e => e.Id);
        var (established, probable) = (rows[0].Established, rows[0].Probable);
        return new(filter.Level switch { "établi" => established, "probable" => probable, _ => established + probable }, established, probable,
            [.. rows.Where(r => r.After is not null).Select(r => new PassageShown(episodes[r.Before!.Value], episodes[r.After!.Value], r.Months, r.Doubts == "" ? "établi" : "probable", r.Doubts.Split('|', StringSplitOptions.RemoveEmptyEntries)))]);
    }
}
