using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Les passages d'un secteur à l'autre, et entre cabinet et lobbying. Calculés chaque nuit : les lire à la demande relirait deux millions de fonctions.
internal static class Moves
{
    internal const string ToPrivate = "public-prive", ToPublic = "prive-public", Lobbying = "cabinet-lobbying";

    private const string Idle = @"^\W*(en )?((pré-?)?retrait|pensions? (de retraite|civile)|(indemnités? )?ch[oô]mage|demandeu[rs]e?s?\M"
        + "|(en )?recherche d.emploi|sans emploi|contrat de s[ée]curisation professionnel)";

    private const string Leave = @"e.kind = 'fonction' AND e.title ~* '\mdisponibilité\M'";

    // Une fonction que son intitulé rattache au Gouvernement ou à l'État est exercée en leur nom, même auprès d'une société.
    private const string Envoy = "e.kind = 'fonction' AND e.title ILIKE ANY ('{%commissaire%,%représentant%,%contrôle%,%controle%}') "
        + "AND e.title ~* '\\m(gouvernement|[éÉe]tat)\\M'";

    // Un siège dans un conseil, sans le présider ni diriger.
    private const string Seat = """
        e.kind = 'fonction' AND (e.title ILIKE '%conseil%' AND e.title ~* '\mconseils? (d.administration|de surveillance)\M'
            AND e.title !~* '^\W*(vice.)?(président|direct|secrétaire|chargé|conseill|agent)'
            OR e.title ILIKE ANY ('{%censeur%,administrat%}') AND e.title ~* '^\W*(censeur|administrat(eur|rice))s?( (titulaire|suppléant|suppléante)s?)?\W*$')
        """;

    // Le secteur d'un organisme avant qu'il change de forme juridique, d'après l'historique SIRENE. Peu en ont changé.
    private static string Past(string schema) => $"SELECT from_id AS org_id, label AS sector, ends_on FROM {schema}.edge WHERE kind = '{Claim.FormerSector}'";

    // Un mandat ou une collaboration parlementaire est public, quel que soit l'organisme rapproché. Une nomination par l'État l'est aussi quand l'organisme n'est pas lu.
    // Siéger au conseil d'un organisme, même nommé par décret, être membre d'un groupe ou détenir une part n'est pas un emploi.
    // Seules comptent les personnes qui ont une fonction privée ou de représentant d'intérêts : les autres, presque toutes, n'ont pas pu passer d'un secteur à l'autre.
    // OFFSET 0 écarte d'abord les autres personnes : les intitulés ne se lisent qu'ensuite.
    // Un suppléant qui n'a pas siégé n'a pas exercé. Une retraite ou une période sans emploi, parfois déclarée comme une activité, n'en est pas une.
    // Une mise en disponibilité ouvre une absence : la personne n'exerce plus dès ce jour, même si l'acte paraît plus tard.
    // Over : quand la fonction est sûrement finie, selon la précision de la date. Until : la fin écrite, sinon la dernière pièce qui dit la fonction exercée.
    // Held : jusqu'où la personne exerçait déjà dans le même secteur. Public_until, private_until : jusqu'où elle a exercé dans chacun, parmi les fonctions commencées avant.
    private static string Steps(string schema) => $$"""
        SELECT s.*, max(coalesce(ends_on, 'infinity')) OVER (PARTITION BY person_id, sector ORDER BY since, id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS held,
            max(until) FILTER (WHERE sector = 'public') OVER earlier AS public_until, max(until) FILTER (WHERE sector = 'privé') OVER earlier AS private_until
        FROM (SELECT e.id, e.person_id, e.org_id, e.starts_on, e.ends_on, coalesce(e.starts_on, e.first_seen) AS since,
                CASE WHEN {{Leave}} THEN coalesce(e.starts_on, e.ends_on)
                    ELSE e.ends_on + CASE e.ends_precision WHEN 'year' THEN interval '1 year' WHEN 'month' THEN interval '1 month' ELSE interval '0' END END AS over,
                CASE WHEN {{Leave}} THEN coalesce(e.starts_on, e.ends_on, e.last_seen) ELSE coalesce(e.ends_on, e.last_seen) END AS until,
                e.kind = 'représentation d''intérêts' AS lobbyist,
                concat_ws(' ', e.title, o.name) AS text, e.level = 'probable' AS person_doubted, o.sector_level IS NOT DISTINCT FROM 'probable' AS sector_doubted,
                CASE WHEN e.kind IN ('fonction gouvernementale', 'mandat', 'mandat électif', 'collaboration parlementaire') OR {{Envoy}} THEN 'public'
                    WHEN e.kind = 'fonction' THEN coalesce(p.sector, o.sector, 'public') ELSE coalesce(p.sector, o.sector) END AS sector,
                CASE WHEN e.kind = 'fonction gouvernementale' THEN 'gouvernement' WHEN e.kind IN ('mandat', 'mandat électif') THEN 'mandat'
                    WHEN e.kind = 'collaboration parlementaire' THEN 'parlement'
                    WHEN concat_ws(' ', e.title, o.name) ~* '\mcabinet\M' THEN 'cabinet' ELSE 'administration' END AS office
            FROM (SELECT * FROM {{schema}}.episode WHERE kind NOT IN ('fonction parlementaire', 'participation financière', 'direction', 'suppléance')
                    AND person_id IN (SELECT x.person_id FROM {{schema}}.episode x LEFT JOIN {{schema}}.org y ON y.id = x.org_id
                        WHERE y.sector = 'privé' OR y.id = ANY (ARRAY(SELECT org_id FROM past WHERE sector = 'privé')) OR x.kind = 'représentation d''intérêts')
                    OFFSET 0) e LEFT JOIN {{schema}}.org o ON o.id = e.org_id
                LEFT JOIN LATERAL (SELECT sector FROM past WHERE org_id = e.org_id AND ends_on >= coalesce(e.starts_on, e.first_seen) ORDER BY ends_on LIMIT 1) p ON true
            WHERE (e.kind = 'fonction' OR e.title !~* '{{Idle}}') AND ({{Seat}}) IS NOT TRUE) s
        WINDOW earlier AS (PARTITION BY person_id ORDER BY since RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW EXCLUDE GROUP)
        """;

    // Aucune pièce ne donne cet organisme avec certitude.
    private static string Unsure(string schema, string step) => $"""
        {step}.org_id IS NOT NULL AND NOT EXISTS (SELECT FROM {schema}.episode_evidence v JOIN core.claim c ON c.id = v.claim_id
            JOIN {schema}.org_member n ON n.mention_id = c.org_id
            WHERE v.episode_id = {step}.id AND n.level = 'établi')
        """;

    // Ce qui empêche de dire le passage établi. Vide : rien.
    private static string Doubts(string schema, string overlap) => $"""
        concat_ws('|', {overlap}, CASE WHEN a.person_doubted OR b.person_doubted THEN 'personne' END,
            CASE WHEN a.sector_doubted OR b.sector_doubted THEN 'secteur' END, CASE WHEN {Unsure(schema, "a")} OR {Unsure(schema, "b")} THEN 'organisme' END)
        """;

    // Chaque début d'exercice dans le nouveau secteur, avec chacune des fonctions quittées avant.
    // Rien si la personne y exerçait déjà, si elle exerçait encore dans l'ancien, ou si les dates ne donnent pas l'ordre.
    // Quand la fin de la première n'est pas écrite, ou que sa précision ne la place pas avant l'autre, les deux ont pu se chevaucher : le passage n'est que probable.
    private static string Following(string schema, string way)
    {
        var (left, right, until, office, employer) = way == ToPublic
            ? ("privé", "public", "b.private_until", "b.office", "a.org_id")
            : ("public", "privé", "b.public_until", "a.office", "b.org_id");
        return $"""
            SELECT '{way}', a.id, b.id, b.since, a.until, (extract(year FROM age(b.since, a.until)) * 12 + extract(month FROM age(b.since, a.until)))::int, {office}, {employer},
                {Doubts(schema, "CASE WHEN a.over IS NULL THEN 'fin non écrite' WHEN a.over > b.since THEN 'même période' END")}
            FROM steps b JOIN steps a ON a.person_id = b.person_id AND a.since < b.since AND a.until <= b.since
            WHERE a.sector = '{left}' AND b.sector = '{right}' AND b.starts_on IS NOT NULL AND (b.held IS NULL OR b.held <= a.since) AND {until} <= b.since
            """;
    }

    // Le répertoire des représentants d'intérêts ne date pas les personnes et garde les anciennes : rien ne dit laquelle des deux fonctions vient d'abord.
    private static string Both(string schema) => $"""
        SELECT '{Lobbying}', a.id, b.id, a.since, a.since, NULL::int, a.office, b.org_id, {Doubts(schema, "NULL")}
        FROM steps b JOIN steps a ON a.person_id = b.person_id AND b.lobbyist AND a.office IN ('cabinet', 'parlement') AND a.sector = 'public' AND NOT a.lobbyist
        """;

    // Lit les épisodes, les fiches et les liens déjà écrits.
    internal static string Write(string schema) => $"""
        WITH past AS MATERIALIZED ({Past(schema)}), steps AS MATERIALIZED ({Steps(schema)})
        INSERT INTO {schema}.passage (way, before_id, after_id, since, left_on, months, office, org_id, doubts)
        {Following(schema, ToPrivate)} UNION ALL {Following(schema, ToPublic)} UNION ALL {Both(schema)};
        ANALYZE {schema}.passage;
        """;
}
