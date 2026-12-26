using Dapper;
using Npgsql;

namespace Demotrack.Core.Api;

// Un rôle présent dans les données : « marché:titulaire », ou une fonction, « mandat ». Cards : combien de fiches l'ont.
internal sealed record RoleShown(string Key, string Kind, string? Role, long Cards);
// Total : le nombre d'activités ou de fonctions. Proof : la pièce la plus récente de la période.
internal sealed record HeldShown(int Total, int? First, int? Last, string Level, Guid Proof, Doubt[] Doubts);
internal sealed record CrossingShown(NodeShown Card, HeldShown First, HeldShown Second);
internal sealed record CrossingsShown(RoleShown[] Roles, int Total, CrossingShown[] Items);

// Les fiches qui ont deux rôles. Un rôle est une participation à une activité, ou une fonction exercée.
internal static class Crossings
{
    internal const int PageSize = 50;

    private sealed record Row(string Kind, Guid Id, string Name, long FirstTotal, int? FirstFrom, int? FirstTo, string FirstLevel, Guid FirstProof, long SecondTotal, int? SecondFrom, int? SecondTo, string SecondLevel, Guid SecondProof, int Total);

    internal static async Task<CrossingsShown?> ReadAsync(NpgsqlConnection db, string? first, string? second, int? from, int? to, int page, CancellationToken token)
    {
        var roles = (await db.QueryAsync<RoleShown>(new CommandDefinition($"""
            SELECT kind || ':' || role AS key, kind, role, count(*) AS cards FROM {Database.Live}.role_held GROUP BY kind, role
            UNION ALL SELECT kind, kind, NULL, count(DISTINCT person_id) FROM {Database.Live}.episode GROUP BY kind ORDER BY 1
            """, cancellationToken: token))).ToArray();
        var asked = new[] { first, second }.Select(key => roles.FirstOrDefault(r => r.Key == key)).ToArray();
        if (asked is not [{ } one, { } two])
            return new(roles, 0, []);
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH one AS ({Holders(one, "One")}), two AS ({Holders(two, "Two")}),
                both_held AS (SELECT o.card_kind, o.card_id, o.total AS t1, o.since AS f1, o.until AS l1, o.level AS v1, o.proof AS p1, t.total AS t2, t.since AS f2, t.until AS l2, t.level AS v2, t.proof AS p2, count(*) OVER ()::int AS total
                    FROM one o JOIN two t USING (card_id) ORDER BY least(o.total, t.total) DESC, greatest(o.total, t.total) DESC, o.card_id LIMIT {PageSize} OFFSET @skip)
            SELECT b.card_kind AS kind, b.card_id AS id, coalesce(p.name, o.name) AS name, t1 AS firstTotal, f1 AS firstFrom, l1 AS firstTo, v1 AS firstLevel, p1 AS firstProof, t2 AS secondTotal, f2 AS secondFrom, l2 AS secondTo, v2 AS secondLevel, p2 AS secondProof, b.total
            FROM both_held b LEFT JOIN {Database.Live}.person p ON p.id = b.card_id LEFT JOIN {Database.Live}.org o ON o.id = b.card_id ORDER BY least(t1, t2) DESC, greatest(t1, t2) DESC, b.card_id
            """, new { kindOne = one.Kind, roleOne = one.Role, kindTwo = two.Kind, roleTwo = two.Role, years = Paths.Years(from, to), skip = (page - 1) * PageSize }, cancellationToken: token))).ToArray();
        // Une fonction se prouve par la pièce la plus récente, de la période s'il y en a une.
        var episodes = (await db.QueryAsync<(Guid Episode, Guid Claim)>(new CommandDefinition($"""
            SELECT DISTINCT ON (v.episode_id) v.episode_id, v.claim_id FROM {Database.Live}.episode_evidence v JOIN core.document d ON d.id = v.document_id JOIN core.claim c ON c.id = v.claim_id
                CROSS JOIN LATERAL (SELECT coalesce((c.attributes->>'déclaré_le')::date, d.published_on) AS day) said
            WHERE v.episode_id = ANY (@ids) ORDER BY v.episode_id, coalesce(@years::int[] IS NULL OR extract(year FROM said.day)::int = ANY (@years), false) DESC, said.day DESC NULLS LAST, v.claim_id
            """, new { ids = rows.SelectMany(r => new[] { r.FirstProof, r.SecondProof }).ToArray(), years = Paths.Years(from, to) }, cancellationToken: token))).ToDictionary(e => e.Episode, e => e.Claim);
        var doubts = await Doubts.ReadAsync(db, rows.SelectMany(r => new[] { Of(r.FirstProof), Of(r.SecondProof) }), rows.Select(r => r.Id), token);
        return new(roles, rows.FirstOrDefault()?.Total ?? 0, [.. rows.Select(r => new CrossingShown(new(r.Kind, r.Id, r.Name),
            Held(r.Id, r.FirstTotal, r.FirstFrom, r.FirstTo, r.FirstLevel, Of(r.FirstProof)), Held(r.Id, r.SecondTotal, r.SecondFrom, r.SecondTo, r.SecondLevel, Of(r.SecondProof))))]);

        Guid Of(Guid proof) => episodes.GetValueOrDefault(proof, proof);
        HeldShown Held(Guid card, long total, int? since, int? until, string level, Guid proof) => new((int)total, since, until, level, proof, level == "probable" ? [.. doubts[proof].Where(d => d.Id == card)] : []);
    }

    private static string Holders(RoleShown role, string side) => role.Role is null ? $"""
        SELECT 'personne' AS card_kind, person_id AS card_id, count(*) AS total, min(y.since) AS since, max(y.until) AS until, CASE WHEN bool_or(level = 'établi') THEN 'établi' ELSE 'probable' END AS level,
            (array_agg(id ORDER BY y.until DESC NULLS LAST, id))[1] AS proof
        FROM {Database.Live}.episode, LATERAL (SELECT min(u) AS since, max(u) AS until FROM unnest(years) u WHERE @years::int[] IS NULL OR u = ANY (@years)) y
        WHERE kind = @kind{side} AND (@years::int[] IS NULL OR years && @years) GROUP BY person_id
        """ : $"""
        SELECT card_kind, card_id, sum(u.done) AS total, min(nullif(u.year, 0)) AS since, max(nullif(u.year, 0)) AS until, level, (array_agg(u.proof ORDER BY u.year DESC))[1] AS proof
        FROM {Database.Live}.role_held, LATERAL unnest(years, counts, proofs) u (year, done, proof)
        WHERE kind = @kind{side} AND role = @role{side} AND (@years::int[] IS NULL OR u.year = ANY (@years)) GROUP BY card_kind, card_id, level
        """;
}
