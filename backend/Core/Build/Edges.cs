using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Un lien entre deux fiches : il tient à un épisode, ou à un fait entre organismes.
internal sealed record Edge(Guid Id, string Kind, bool FromPerson, Guid From, bool ToPerson, Guid To, string? Label, DateOnly? Start, DateOnly? End,
    Guid? Episode, Fact? Fact, int[] Years);

internal static class Edges
{
    // Ce que chaque fiche a fait, par type d'activité et par rôle : toutes les activités comptent, même celles qui réunissent beaucoup de monde.
    // Un dépôt annulé ne compte pas. Lit la table « taking » que Shared prépare.
    internal static string Roles(string schema) => $"""
        INSERT INTO {schema}.role_held (card_kind, card_id, kind, role, years, counts, proofs, level)
        SELECT card_kind, card_id, kind, role, array_agg(year ORDER BY year), array_agg(done ORDER BY year), array_agg(right(latest, 36)::uuid ORDER BY year),
            CASE WHEN bool_or(sure) THEN 'établi' ELSE 'probable' END
        FROM (SELECT c.kind AS card_kind, c.id AS card_id, a.kind, r.role, coalesce(extract(year FROM a.starts_on)::int, 0) AS year, count(*)::int AS done,
                max((coalesce(to_char(a.starts_on, 'YYYYMMDD'), '') || a.id::text) COLLATE "C") AS latest, bool_or(c.sure) AS sure
            FROM taking c JOIN core.activity a ON a.id = c.activity_id AND a.status IS DISTINCT FROM '{Activity.Cancelled}', unnest(c.roles) r (role)
            GROUP BY c.kind, c.id, a.kind, r.role, year) y
        GROUP BY card_kind, card_id, kind, role;
        ANALYZE {schema}.role_held;
        """;

    // Une activité qui réunit plus de participants, avec ou sans fiche, ne rapproche personne : un scrutin, une proposition signée par tout un groupe.
    private const int MostSharing = 20;

    // Une fiche reliée à plus de fiches que cela par un même type de lien ne rapproche personne par ce type : l'Assemblée, un ministère, une grande commission.
    internal const int MostNeighbours = 200;

    internal static string Crowds(string schema) => $"""
        CREATE TEMP TABLE crowd ON COMMIT DROP AS SELECT kind, near
            FROM (SELECT kind, from_id AS near, to_id AS far FROM {schema}.edge UNION SELECT kind, to_id, from_id FROM {schema}.edge) n
            WHERE near <> far GROUP BY kind, near HAVING count(*) > {MostNeighbours};
        UPDATE {schema}.edge SET from_crowded = (kind, from_id) IN (SELECT kind, near FROM crowd), to_crowded = (kind, to_id) IN (SELECT kind, near FROM crowd)
            WHERE (kind, from_id) IN (SELECT kind, near FROM crowd) OR (kind, to_id) IN (SELECT kind, near FROM crowd);
        """;

    // Relie deux fiches qui ont pris part à une même activité : un lien par paire et par type, quelle que soit la source.
    // Un élu que la source nomme sans qu'il ait voté, comme un ministre, n'est pas un votant.
    // retired : les versions remplacées, à ne pas compter deux fois. Un lien est établi si une activité au moins l'est des deux côtés. Elle lui sert alors de pièce.
    internal static string Shared(string schema, string retired) => $"""
        SET LOCAL work_mem = '128MB';
        CREATE TEMP TABLE taking ON COMMIT DROP AS SELECT * FROM (
            SELECT activity_id, kind, id, bool_or(level = 'établi') AS sure, array_agg(DISTINCT role) AS roles,
                count(*) OVER (PARTITION BY activity_id) AS present, bool_and(level IS NOT NULL) AS carded
            FROM (
                SELECT t.activity_id, 'personne' AS kind, coalesce(m.person_id, t.person_id) AS id, m.level,
                    CASE WHEN split_part(t.value, ', ', 1) = '{Participation.NonVoter}' THEN '{Participation.NonVoter}' ELSE t.role END AS role
                FROM core.participation t LEFT JOIN {schema}.person_member m ON m.mention_id = t.person_id
                WHERE t.until_build IS NULL AND t.person_id IS NOT NULL AND t.role NOT IN ('{Participation.Excused}', '{Participation.Absent}')
                UNION ALL SELECT t.activity_id, 'organisme', coalesce(m.org_id, t.org_id), m.level, t.role
                FROM core.participation t LEFT JOIN {schema}.org_member m ON m.mention_id = t.org_id
                WHERE t.until_build IS NULL AND t.org_id IS NOT NULL) c
            WHERE activity_id NOT IN (SELECT id FROM {retired}) GROUP BY activity_id, kind, id) v WHERE carded;
        ANALYZE taking;
        CREATE TEMP TABLE pair ON COMMIT DROP AS
            SELECT a.activity_id, a.kind AS from_kind, a.id AS from_id, b.kind AS to_kind, b.id AS to_id, a.sure AND b.sure AS sure, a.roles AS from_roles, b.roles AS to_roles
            FROM taking a JOIN taking b ON b.activity_id = a.activity_id AND a.id < b.id WHERE a.present <= {MostSharing} AND b.present <= {MostSharing};
        ANALYZE pair;
        INSERT INTO {schema}.edge (id, kind, from_kind, from_id, to_kind, to_id, starts_on, ends_on, last_seen, activity_id, years, counts, recent, shared,
            from_roles, to_roles, level, source, record_key)
        SELECT md5(concat_ws('|', g.kind, g.from_id, g.to_id))::uuid, g.kind, g.from_kind, g.from_id, g.to_kind, g.to_id, g.first, g.last, a.last_seen, a.id,
            g.years, g.counts, g.recent, g.shared, ARRAY(SELECT DISTINCT unnest(string_to_array(g.from_roles, '|')) ORDER BY 1),
            ARRAY(SELECT DISTINCT unnest(string_to_array(g.to_roles, '|')) ORDER BY 1), CASE WHEN g.sure THEN 'établi' ELSE 'probable' END, a.source, a.record_key
        FROM (SELECT kind, from_kind, from_id, to_kind, to_id, min(first) AS first, max(last) AS last, sum(shared)::int AS shared, bool_or(sure) AS sure,
                string_agg(DISTINCT from_roles, '|') AS from_roles, string_agg(DISTINCT to_roles, '|') AS to_roles,
                (array_agg(latest ORDER BY sure DESC, year DESC))[1] AS latest, array_agg(year ORDER BY year) AS years, array_agg(shared ORDER BY year) AS counts,
                string_to_array(string_agg(recent, '|' ORDER BY year), '|')::uuid[] AS recent
            FROM (SELECT a.kind, p.from_kind, p.from_id, p.to_kind, p.to_id, coalesce(extract(year FROM a.starts_on)::int, 0) AS year,
                    min(a.starts_on) AS first, max(a.starts_on) AS last, count(*)::int AS shared, bool_or(p.sure) AS sure,
                    string_agg(DISTINCT array_to_string(p.from_roles, '|'), '|') AS from_roles, string_agg(DISTINCT array_to_string(p.to_roles, '|'), '|') AS to_roles,
                    (array_agg(a.id ORDER BY p.sure DESC, a.starts_on DESC NULLS LAST, a.record_key DESC, a.id))[1] AS latest,
                    array_to_string((array_agg(a.id ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC, a.id))[1:3], '|') AS recent
                FROM pair p JOIN core.activity a ON a.id = p.activity_id GROUP BY a.kind, p.from_kind, p.from_id, p.to_kind, p.to_id, year) y
            GROUP BY kind, from_kind, from_id, to_kind, to_id) g JOIN core.activity a ON a.id = g.latest;
        """;

    // D'un conseiller ou d'un collaborateur vers l'élu ou le ministre qu'il sert.
    internal const string WorksFor = "travaille pour";

    // org : la fiche de chaque mention d'organisme. siren : la fiche de ce numéro, si une seule le porte.
    internal static Edge[] Build(IEnumerable<(Fact Fact, Guid Card)> renamings, IEnumerable<Episode> episodes, IEnumerable<Fact> facts,
        Func<Guid, Guid> org, Func<string, Guid?> siren)
    {
        var held = episodes.ToArray();
        // Une société est reprise quand elle cesse et que son siège passe à une autre, à un mois près. Vendre un établissement ne suffit pas.
        var closed = facts.Where(f => f.Kind == Claim.Closing).ToLookup(f => f.Attributes["siret"], f => f.StartsOn);
        return
        [
            .. held.Where(e => e.Org is not null).Select(e => Of(e, e.Kind, false, e.Org!.Value)),
            .. held.Where(e => e.Other is { } other && other != e.Person).Select(e => Of(e, WorksFor, true, e.Other!.Value)),
            // Un ancien nom ou un ancien secteur relie une fiche à elle-même : il se publie, se prouve et se retire comme les autres liens.
            .. renamings.Select(r => new Edge(Ids.From("lien", r.Fact.Id.ToString(), r.Card.ToString()), r.Fact.Kind, false, r.Card, false, r.Card, r.Fact.Title,
                r.Fact.StartsOn, r.Fact.EndsOn, null, r.Fact, [])),
            // Une création et une suppression ne touchent qu'un service : le lien le relie à lui-même. Une fois par texte.
            .. facts.Where(f => f.Kind is Claim.Created or Claim.Abolished && f.OrgId is not null)
                .GroupBy(f => (f.Kind, Card: org(f.OrgId!.Value), Act: f.Attributes["texte"]))
                .Select(g => (g.Key, Fact: g.OrderBy(f => f.StartsOn).ThenBy(f => f.Id).First()))
                .Select(g => new Edge(Ids.From("lien", g.Key.Kind, g.Key.Card.ToString(), g.Key.Act), g.Key.Kind, false, g.Key.Card, false, g.Key.Card, g.Fact.Title,
                    g.Fact.StartsOn, null, null, g.Fact, [])),
            // Du service vers celui dont il dépend. Le même lien lu plusieurs fois garde, pour chaque année, sa pièce la plus récente. Chaque décret d'attributions reste.
            .. facts.Where(f => f.PersonId is null && (f.Attributes.GetValueOrDefault("siret") is not { } seat || Ceased(seat, f.StartsOn)))
                .Select(f => (Fact: f, From: Card(f.OrgId, f, "siren"), To: Card(f.OtherOrgId, f, "siren_remplacé")))
                .Where(f => f is { From: not null, To: not null }).Select(f => (f.Fact, From: f.From!.Value, To: f.To!.Value))
                .Where(f => f.From != f.To).GroupBy(f => (f.Fact.Kind, f.From, f.To, Act: f.Fact.Attributes.GetValueOrDefault("texte"))).SelectMany(Yearly)
        ];

        bool Ceased(string seat, DateOnly? moved) => closed[seat].Any(on => Math.Abs(on!.Value.DayNumber - moved?.DayNumber ?? int.MaxValue) <= 31);

        static IEnumerable<Edge> Yearly(IEnumerable<(Fact Fact, Guid From, Guid To)> same)
        {
            var (known, first) = (new HashSet<int>(), true);
            foreach (var (f, from, to) in same.OrderByDescending(f => f.Fact.LastSeen).ThenBy(f => f.Fact.Id))
            {
                // Un fait daté sans fin, comme une succession, ne vaut que pour son année. Un groupe dure tant que le registre le dit.
                // Un décret sans date d'effet vaut pour l'année où il paraît, pas pour celle de l'archive qui le contient.
                var on = f.StartsOn ?? SourceDate.Parse(f.Attributes.GetValueOrDefault("publié_le"))?.Value;
                var years = Years(on, f.EndsOn, f.FirstSeen, f.LastSeen, on is not null && f.Kind != Claim.Grouping).Where(known.Add).ToArray();
                string[] act = f.Attributes.GetValueOrDefault("texte") is { } text ? [text] : [];
                var id = first ? Ids.From(["lien", f.Kind, from.ToString(), to.ToString(), .. act]) : Ids.From("lien", f.Id.ToString(), from.ToString(), to.ToString());
                if (first || years.Length > 0)
                    yield return new Edge(id, f.Kind, false, from, false, to, null, f.StartsOn, f.EndsOn, null, f, years);
                first = false;
            }
        }

        Guid? Card(Guid? mention, Fact fact, string number) =>
            mention is { } known ? org(known) : fact.Attributes.GetValueOrDefault(number) is { } value ? siren(value) : null;
    }

    private static Edge Of(Episode episode, string kind, bool toPerson, Guid to) =>
        new(Ids.From("lien", episode.Id.ToString(), to.ToString()), kind, true, episode.Person, toPerson, to, episode.Title, episode.Start?.On, episode.End?.On, episode.Id, null,
            Years(episode));

    // Les années où le lien est certain. Sans date écrite, seules comptent celles où une pièce le dit. ended : la fin est attestée sans date, ou n'a pas de sens.
    internal static int[] Years(Episode episode) =>
        Years(episode.Start?.On, episode.End?.On, episode.FirstSeen, episode.LastSeen, episode.Proofs.Any(p => p.Proves.Contains("fin")));

    private static int[] Years(DateOnly? start, DateOnly? end, DateOnly first, DateOnly last, bool ended)
    {
        var to = end?.Year ?? (ended ? start?.Year : last.Year);
        var from = start?.Year ?? Math.Min(first.Year, to ?? first.Year);
        return to >= from ? [.. Enumerable.Range(from, to.Value - from + 1)] : [];
    }
}
