using System.Text.Json;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Npgsql;

namespace Demotrack.Core.Api;

// Way : le sens. Office : le type de fonction publique. Sought : des mots des deux fonctions ou des deux organismes, et l'année où la seconde commence, ou celle du cabinet.
// Organization : l'organisme privé, ou celui du représentant d'intérêts.
internal sealed record PassageFilter(string? Way, string? Office, string? Level, Wanted Sought, Guid? Organization = null);
// Months : le délai entre les deux, au plus quand la fin de la première n'est pas écrite. Vide quand l'ordre est inconnu.
internal sealed record PassageShown(EpisodeShown Before, EpisodeShown After, int? Months, string Level, string[] Doubts);
internal sealed record PassagesShown(long Total, long Established, long Probable, PassageShown[] Items, FlowsShown Flows);
// Chaque nombre est celui de la liste, une fois filtrée par ce type de fonction, par cet organisme, ou par les deux. Une personne qui a eu deux types de fonction compte dans les deux.
internal sealed record FlowShown(string Office, Guid Organization, long Total);
internal sealed record FlowEnd(string Key, string Name, long Total);
// Organizations : les plus fréquents seulement.
internal sealed record FlowsShown(FlowEnd[] Offices, FlowEnd[] Organizations, FlowShown[] Links);

// Les personnes passées du public au privé ou du privé au public, et celles qui ont exercé dans un cabinet ou auprès d'un parlementaire, et comme représentant d'intérêts.
internal static class Passages
{
    private const string ToPublic = "prive-public", Lobbying = "cabinet-lobbying";

    private const string Idle = @"^\W*(en )?((pré-?)?retrait|pensions? (de retraite|civile)|(indemnités? )?ch[oô]mage|demandeu[rs]e?s?\M|(en )?recherche d.emploi|sans emploi|contrat de s[ée]curisation professionnel)";

    private const string Leave = @"e.kind = 'fonction' AND e.title ~* '\mdisponibilité\M'";

    // Une fonction que son intitulé rattache au Gouvernement ou à l'État est exercée en leur nom, même auprès d'une société.
    private const string Envoy = "e.kind = 'fonction' AND e.title ILIKE ANY ('{%commissaire%,%représentant%,%contrôle%,%controle%}') AND e.title ~* '\\m(gouvernement|[éÉe]tat)\\M'";

    // Un siège dans un conseil, sans le présider ni diriger.
    private const string Seat = """
        e.kind = 'fonction' AND (e.title ILIKE '%conseil%' AND e.title ~* '\mconseils? (d.administration|de surveillance)\M' AND e.title !~* '^\W*(vice.)?(président|direct|secrétaire|chargé|conseill|agent)'
            OR e.title ILIKE ANY ('{%censeur%,administrat%}') AND e.title ~* '^\W*(censeur|administrat(eur|rice))s?( (titulaire|suppléant|suppléante)s?)?\W*$')
        """;

    // Le secteur d'un organisme avant qu'il change de forme juridique, d'après l'historique SIRENE. Peu en ont changé.
    private const string Past = $"SELECT from_id AS org_id, label AS sector, ends_on FROM {Database.Live}.edge WHERE kind = '{Claim.FormerSector}'";

    // Un mandat ou une collaboration parlementaire est public, quel que soit l'organisme rapproché. Une nomination par l'État l'est aussi quand l'organisme n'est pas lu.
    // Siéger au conseil d'un organisme, même nommé par décret, être membre d'un groupe ou détenir une part n'est pas un emploi.
    // Seules comptent les personnes qui ont une fonction privée ou de représentant d'intérêts : les autres, presque toutes, n'ont pas pu passer d'un secteur à l'autre.
    // OFFSET 0 écarte d'abord les autres personnes : les intitulés ne se lisent qu'ensuite.
    // Un suppléant qui n'a pas siégé n'a pas exercé. Une retraite ou une période sans emploi, parfois déclarée comme une activité, n'en est pas une.
    // Une mise en disponibilité ouvre une absence : la personne n'exerce plus dès ce jour, même si l'acte paraît plus tard.
    // Over : quand la fonction est sûrement finie, selon la précision de la date. Until : la fin écrite, sinon la dernière pièce qui dit la fonction exercée. Held : jusqu'où la personne exerçait déjà dans le même secteur. Public_until, private_until : jusqu'où elle a exercé dans chacun, parmi les fonctions commencées avant.
    private const string Steps = $$"""
        SELECT s.*, max(coalesce(ends_on, 'infinity')) OVER (PARTITION BY person_id, sector ORDER BY since, id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS held,
            max(until) FILTER (WHERE sector = 'public') OVER earlier AS public_until, max(until) FILTER (WHERE sector = 'privé') OVER earlier AS private_until
        FROM (SELECT e.id, e.person_id, e.org_id, e.starts_on, e.ends_on, coalesce(e.starts_on, e.first_seen) AS since,
                CASE WHEN {{Leave}} THEN coalesce(e.starts_on, e.ends_on)
                    ELSE e.ends_on + CASE e.ends_precision WHEN 'year' THEN interval '1 year' WHEN 'month' THEN interval '1 month' ELSE interval '0' END END AS over,
                CASE WHEN {{Leave}} THEN coalesce(e.starts_on, e.ends_on, e.last_seen) ELSE coalesce(e.ends_on, e.last_seen) END AS until,
                e.kind = 'représentation d''intérêts' AS lobbyist,
                concat_ws(' ', e.title, o.name) AS text, e.level = 'probable' AS person_doubted, o.sector_level IS NOT DISTINCT FROM 'probable' AS sector_doubted,
                CASE WHEN e.kind IN ('fonction gouvernementale', 'mandat', 'mandat électif', 'collaboration parlementaire') OR {{Envoy}} THEN 'public' WHEN e.kind = 'fonction' THEN coalesce(p.sector, o.sector, 'public') ELSE coalesce(p.sector, o.sector) END AS sector,
                CASE WHEN e.kind = 'fonction gouvernementale' THEN 'gouvernement' WHEN e.kind IN ('mandat', 'mandat électif') THEN 'mandat' WHEN e.kind = 'collaboration parlementaire' THEN 'parlement'
                    WHEN concat_ws(' ', e.title, o.name) ~* '\mcabinet\M' THEN 'cabinet' ELSE 'administration' END AS office
            FROM (SELECT * FROM {{Database.Live}}.episode WHERE kind NOT IN ('fonction parlementaire', 'participation financière', 'direction', 'suppléance')
                    AND person_id IN (SELECT x.person_id FROM {{Database.Live}}.episode x LEFT JOIN {{Database.Live}}.org y ON y.id = x.org_id WHERE y.sector = 'privé' OR y.id = ANY (ARRAY(SELECT org_id FROM past WHERE sector = 'privé')) OR x.kind = 'représentation d''intérêts')
                    OFFSET 0) e LEFT JOIN {{Database.Live}}.org o ON o.id = e.org_id
                LEFT JOIN LATERAL (SELECT sector FROM past WHERE org_id = e.org_id AND ends_on >= coalesce(e.starts_on, e.first_seen) ORDER BY ends_on LIMIT 1) p ON true
            WHERE (e.kind = 'fonction' OR e.title !~* '{{Idle}}') AND ({{Seat}}) IS NOT TRUE) s
        WINDOW earlier AS (PARTITION BY person_id ORDER BY since RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW EXCLUDE GROUP)
        """;

    // Aucune pièce ne donne cet organisme avec certitude.
    private static string Unsure(string step) => $"""
        {step}.org_id IS NOT NULL AND NOT EXISTS (SELECT FROM {Database.Live}.episode_evidence v JOIN core.claim c ON c.id = v.claim_id JOIN {Database.Live}.org_member n ON n.mention_id = c.org_id
            WHERE v.episode_id = {step}.id AND n.level = 'établi')
        """;

    // Ce qui empêche de dire le passage établi. Vide : rien.
    private static string Doubts(string overlap) => $"""
        concat_ws('|', {overlap}, CASE WHEN a.person_doubted OR b.person_doubted THEN 'personne' END,
            CASE WHEN a.sector_doubted OR b.sector_doubted THEN 'secteur' END, CASE WHEN {Unsure("a")} OR {Unsure("b")} THEN 'organisme' END)
        """;

    private const string Kept = "(@office::text IS NULL OR office = @office) AND (@org::uuid IS NULL OR org_id = @org)";
    private const string Level = "(@doubtful::boolean IS NULL OR (doubts <> '') = @doubtful)";
    private const int MostOrganizations = 12;

    // Le premier exercice dans le nouveau secteur, et chaque fonction quittée avant. Rien si la personne y exerçait déjà, si elle exerçait encore dans l'ancien, ou si les dates ne donnent pas l'ordre.
    // Quand la fin de la première n'est pas écrite, ou que sa précision ne la place pas avant l'autre, les deux ont pu se chevaucher : le passage n'est que probable.
    private static readonly string Following = $"""
        SELECT a.id AS before, b.id AS after, b.since, a.until AS left_on, a.text || ' ' || b.text AS text,
            CASE WHEN @left = 'public' THEN a.office ELSE b.office END AS office, CASE WHEN @left = 'public' THEN b.org_id ELSE a.org_id END AS org_id,
            {Doubts("CASE WHEN a.over IS NULL THEN 'fin non écrite' WHEN a.over > b.since THEN 'même période' END")} AS doubts,
            (extract(year FROM age(b.since, a.until)) * 12 + extract(month FROM age(b.since, a.until)))::int AS months
        FROM steps b JOIN steps a ON a.person_id = b.person_id AND a.since < b.since AND a.until <= b.since
        WHERE a.sector = @left AND b.sector = @right AND b.starts_on IS NOT NULL AND (b.held IS NULL OR b.held <= a.since)
            AND CASE WHEN @left = 'public' THEN b.public_until ELSE b.private_until END <= b.since
        """;

    // Le répertoire des représentants d'intérêts ne date pas les personnes et garde les anciennes : rien ne dit laquelle des deux fonctions vient d'abord.
    private static readonly string Both = $"""
        SELECT a.id AS before, b.id AS after, a.since, a.since AS left_on, a.text || ' ' || b.text AS text, a.office, b.org_id, {Doubts("NULL")} AS doubts, NULL::int AS months
        FROM steps b JOIN steps a ON a.person_id = b.person_id AND b.lobbyist AND a.office IN ('cabinet', 'parlement') AND a.sector = 'public' AND NOT a.lobbyist
        """;

    // La dernière fonction quittée, parmi celles que les filtres gardent. Per : une par type de fonction, par organisme, ou les deux.
    private static string Last(string per) => $"""
        SELECT * FROM (SELECT DISTINCT ON (after{per}) * FROM pairs WHERE {Kept} ORDER BY after{per}, left_on DESC, before) f WHERE {Wanted.Matches("text", "since")}
        """;

    internal static async Task<PassagesShown?> ReadAsync(NpgsqlConnection db, PassageFilter filter, int page, int size, CancellationToken token)
    {
        var (left, right) = filter.Way == ToPublic ? ("privé", "public") : ("public", "privé");
        var rows = (await db.QueryAsync<(long Established, long Probable, Guid? Before, Guid? After, int? Months, string Doubts, string? Counts)>(new CommandDefinition($"""
            WITH past AS MATERIALIZED ({Past}), steps AS MATERIALIZED ({Steps}), pairs AS MATERIALIZED ({(filter.Way == Lobbying ? Both : Following)}), found AS MATERIALIZED ({Last("")}),
            listed AS (SELECT * FROM found WHERE {Level} ORDER BY since DESC, months, after LIMIT @size OFFSET @skip)
            SELECT (SELECT count(*) FROM found WHERE doubts = ''), (SELECT count(*) FROM found WHERE doubts <> ''), l.before, l.after, l.months, coalesce(l.doubts, ''), (
                SELECT json_agg(json_build_object('office', office, 'org', org_id, 'total', total)) FROM (
                    SELECT office, NULL::uuid AS org_id, count(*) AS total FROM ({Last(", office")}) o WHERE {Level} GROUP BY office
                    UNION ALL SELECT NULL, org_id, count(*) FROM ({Last(", org_id")}) o WHERE org_id IS NOT NULL AND {Level} GROUP BY org_id
                    UNION ALL SELECT office, org_id, count(*) FROM ({Last(", office, org_id")}) o WHERE org_id IS NOT NULL AND {Level} GROUP BY office, org_id) c)::text
            FROM (SELECT 1) one LEFT JOIN listed l ON true ORDER BY l.since DESC, l.months, l.after
            """, new
        {
            left, right, office = filter.Office, org = filter.Organization, doubtful = filter.Level switch { "établi" => false, "probable" => true, _ => (bool?)null },
            words = filter.Sought.Words, from = filter.Sought.From, to = filter.Sought.To, size, skip = (long)(page - 1) * size
        }, cancellationToken: token))).ToArray();
        var episodes = (await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@ids)", new { ids = rows.SelectMany(r => new[] { r.Before, r.After }).OfType<Guid>().Distinct().ToArray() }, token)).ToDictionary(e => e.Id);
        var (established, probable) = (rows[0].Established, rows[0].Probable);
        return new(filter.Level switch { "établi" => established, "probable" => probable, _ => established + probable }, established, probable,
            [.. rows.Where(r => r.After is not null).Select(r => new PassageShown(episodes[r.Before!.Value], episodes[r.After!.Value], r.Months, r.Doubts == "" ? "établi" : "probable", r.Doubts.Split('|', StringSplitOptions.RemoveEmptyEntries)))], await FlowsAsync(db, rows[0].Counts, token));
    }

    private sealed record Count(string? Office, Guid? Org, long Total);

    private static async Task<FlowsShown> FlowsAsync(NpgsqlConnection db, string? counts, CancellationToken token)
    {
        var all = counts is null ? [] : JsonSerializer.Deserialize<Count[]>(counts, JsonSerializerOptions.Web)!;
        var most = all.Where(c => c.Office is null).OrderByDescending(c => c.Total).ThenBy(c => c.Org).Take(MostOrganizations).ToArray();
        var names = (await Paths.CardsAsync(db, [.. most.Select(c => c.Org!.Value)], token)).ToDictionary(n => n.Id, n => n.Name);
        return new([.. all.Where(c => c.Org is null).OrderByDescending(c => c.Total).ThenBy(c => c.Office, StringComparer.Ordinal).Select(c => new FlowEnd(c.Office!, c.Office!, c.Total))],
            [.. most.Select(c => new FlowEnd($"{c.Org}", names[c.Org!.Value], c.Total))],
            [.. all.Where(c => c.Office is not null && c.Org is { } org && names.ContainsKey(org)).OrderByDescending(c => c.Total).Select(c => new FlowShown(c.Office!, c.Org!.Value, c.Total))]);
    }
}
