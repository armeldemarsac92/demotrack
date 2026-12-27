using Dapper;
using Npgsql;

namespace Demotrack.Core.Api;

// Theirs : la fonction de l'autre personne. From et To : la période où les deux fonctions sont sûrement exercées ensemble. Elle a pu durer plus.
internal sealed record ColleagueShown(EpisodeShown Theirs, Guid Mine, DateOnly From, DateOnly To);
// Mine : les fonctions de la personne dans cet organisme. Total : ses collègues possibles, dont les premiers seulement sont donnés.
internal sealed record WorkplaceShown(Reference Organization, EpisodeShown[] Mine, int Total, ColleagueShown[] Colleagues);
internal sealed record ColleaguesShown(string Name, WorkplaceShown[] Workplaces);

// Les personnes qui ont exercé dans le même organisme en même temps.
internal static class Colleagues
{
    private const int MostShown = 10;

    // Les dates entre lesquelles une fonction est sûrement exercée. « Depuis mars 2019 » : à partir du 31 mars. « Jusqu'en mars 2021 » : jusqu'au 1er.
    // Sans date écrite, seules comptent celles où une pièce la dit exercée. Une fin sans date ne permet rien d'affirmer.
    // Un groupe parlementaire n'est pas un employeur, et détenir une part non plus. Un libellé comme « ADIL » ou « Auteur » réunit plusieurs employeurs : l'organisme doit être identifié.
    private const string Held = $"""
        SELECT * FROM (SELECT e.id, e.person_id, e.org_id,
                CASE WHEN e.starts_on IS NULL THEN e.first_seen ELSE (e.starts_on + CASE e.starts_precision WHEN 'year' THEN interval '1 year' WHEN 'month' THEN interval '1 month' ELSE interval '1 day' END)::date - 1 END AS since,
                CASE WHEN e.ends_on IS NOT NULL THEN e.ends_on WHEN NOT EXISTS (SELECT FROM {Database.Live}.episode_evidence f WHERE f.episode_id = e.id AND 'fin' = ANY (f.proves)) THEN e.last_seen END AS until
            FROM {Database.Live}.episode e JOIN {Database.Live}.org o ON o.id = e.org_id AND o.identified WHERE e.kind NOT IN ('fonction parlementaire', 'participation financière')) h
        WHERE since < until
        """;

    // Deux fonctions qui se succèdent le même jour ne sont pas simultanées.
    private const string Pairs = $"""
        FROM ({Held}) mine JOIN ({Held}) theirs ON theirs.org_id = mine.org_id AND theirs.person_id <> mine.person_id AND greatest(mine.since, theirs.since) < least(mine.until, theirs.until)
        WHERE mine.person_id = @id
        """;

    internal const string Any = $"EXISTS (SELECT {Pairs})";

    internal static async Task<ColleaguesShown?> ReadAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        // Pour chaque collègue, la plus longue période commune.
        var rows = (await db.QueryAsync<(Guid Org, string Name, Guid Mine, Guid Theirs, DateOnly From, DateOnly To, int Total)>(new CommandDefinition($"""
            WITH met AS (SELECT DISTINCT ON (mine.org_id, theirs.person_id) mine.org_id, mine.id AS mine, theirs.id AS theirs, greatest(mine.since, theirs.since) AS since, least(mine.until, theirs.until) AS until {Pairs}
                ORDER BY mine.org_id, theirs.person_id, least(mine.until, theirs.until) - greatest(mine.since, theirs.since) DESC, mine.id, theirs.id),
            ranked AS (SELECT *, row_number() OVER (PARTITION BY org_id ORDER BY until - since DESC, theirs) AS rank, count(*) OVER (PARTITION BY org_id)::int AS total, max(until) OVER (PARTITION BY org_id) AS latest FROM met)
            SELECT o.id, o.name, r.mine, r.theirs, r.since, r.until, r.total FROM ranked r JOIN {Database.Live}.org o ON o.id = r.org_id WHERE r.rank <= {MostShown} ORDER BY r.latest DESC, o.name, o.id, r.rank
            """, new { id }, cancellationToken: token))).ToArray();
        var episodes = (await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@ids) ORDER BY coalesce(e.starts_on, e.last_seen) DESC, e.title, e.id",
            new { ids = rows.SelectMany(r => new[] { r.Mine, r.Theirs }).Distinct().ToArray() }, token)).ToDictionary(e => e.Id);
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, [.. rows.GroupBy(r => (r.Org, r.Name, r.Total)).Select(g => new WorkplaceShown(new(g.Key.Org, g.Key.Name), [.. g.Select(r => r.Mine).Distinct().Select(m => episodes[m])], g.Key.Total,
            [.. g.Select(r => new ColleagueShown(episodes[r.Theirs], r.Mine, r.From, r.To))]))]);
    }
}
