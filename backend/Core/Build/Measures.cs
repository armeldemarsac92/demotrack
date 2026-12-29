using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Build;

// Les mesures d'un calcul, comparées à celles de la version en ligne avant de publier.
internal sealed record Measures(IReadOnlyDictionary<string, long> Volumes, long People, long Organizations, long Episodes,
    double CardsPerName, Precision? Matching)
{
    public Golden? Manual { get; init; }
    public Attachments? Attached { get; init; }

    public Appointments? Appointments { get; init; }

    // Les simples libellés, qu'aucune source n'identifie.
    public long? Unidentified { get; init; }

    public long? Links { get; init; }

    public Lookup? Names { get; init; }

    // Les employeurs que cite une déclaration d'intérêts, et ceux dont le secteur est connu.
    public long? Employers { get; init; }
    public long? Classified { get; init; }

    // Les associations citées comme employeur ou comme cliente, et celles qui ont un numéro officiel.
    public long? Associations { get; init; }
    public long? Numbered { get; init; }

    // Les textes que cite la dernière édition de l'annuaire, personne par personne, et ceux dont l'acte lu est sur la même fiche.
    public long? Cited { get; init; }
    public long? Joined { get; init; }

    // Les fonctions qu'une annonce légale confirme.
    public long? Confirmed { get; init; }

    // Les fonctions que seules des délégations de signature attestent.
    public long? Delegated { get; init; }

    private const double VolumeKept = 0.90;
    private const double PrecisionFloor = 0.98;

    // Volume d'une source : ce que contient la dernière édition lue de chacun de ses fichiers.
    // L'historique conservé ne masque donc pas un fichier tronqué.
    internal static async Task<Measures> TakeAsync(NpgsqlConnection db, string schema, Precision? precision, CancellationToken token)
    {
        var volumes = (await db.QueryAsync<(string Source, long Rows)>(new CommandDefinition("""
            SELECT source, coalesce(sum(rows), 0)::bigint FROM (
                SELECT DISTINCT ON (source, external_id) source,
                    (SELECT sum(value::bigint) FROM jsonb_each_text(reading) WHERE key IN ('person_mention', 'org_mention', 'claim', 'activity', 'participation')) AS rows
                FROM core.document WHERE reader_version IS NOT NULL
                ORDER BY source, external_id, published_on DESC NULLS LAST, checked_at DESC, id) latest
            GROUP BY source ORDER BY source
            """, cancellationToken: token))).ToDictionary(v => v.Source, v => v.Rows);
        var (people, names, organizations, unidentified, episodes, links, employers, classified) = await CountAsync<(long, long, long, long, long, long, long, long)>($"""
            SELECT (SELECT count(*) FROM {schema}.person),
                (SELECT count(DISTINCT lower(public.unaccent(split_part(given_names, ' ', 1) || ' ' || family_name))) FROM {schema}.person),
                (SELECT count(*) FROM {schema}.org), (SELECT count(*) FROM {schema}.org WHERE NOT identified),
                (SELECT count(*) FROM {schema}.episode), (SELECT count(*) FROM {schema}.edge),
                count(DISTINCT o.id), count(DISTINCT o.id) FILTER (WHERE o.sector IS NOT NULL)
                FROM {schema}.episode e JOIN {schema}.org o ON o.id = e.org_id WHERE e.kind IN ('activité professionnelle', 'conseil', 'direction')
                    AND EXISTS (SELECT FROM {schema}.episode_evidence v WHERE v.episode_id = e.id AND v.source = '{Hatvp.Declarations}')
            """);
        var (cited, joined) = await CountAsync<(long, long)>($"""
            SELECT count(*), count(*) FILTER (WHERE EXISTS (SELECT FROM {schema}.person_member c JOIN {schema}.person_member a ON a.person_id = c.person_id
                    JOIN core.person_mention p ON p.id = a.mention_id
                WHERE c.mention_id = m.id AND p.attributes->>'texte' = t))
            FROM core.person_mention m, regexp_split_to_table(m.attributes->>'textes_cités', ' ') t
                WHERE m.source = '{Dila.Directory}' AND m.last_seen = (SELECT max(last_seen) FROM core.person_mention WHERE source = '{Dila.Directory}')
            """);
        var delegated = await CountAsync<long>($"""
            SELECT count(*) FROM (SELECT v.episode_id FROM {schema}.episode_evidence v LEFT JOIN core.claim c ON c.id = v.claim_id
                GROUP BY v.episode_id HAVING bool_and(coalesce(c.attributes->>'mesure' = '{JorfCited.Kind}', false))) e
            """);
        var (associations, numbered) = await Sources.Associations.CountAsync(db, schema, token);
        return new(volumes, people, organizations, episodes, names == 0 ? 0 : Math.Round((double)people / names, 3), precision)
        {
            Unidentified = unidentified, Delegated = delegated, Links = links, Employers = employers, Classified = classified,
            Associations = associations, Numbered = numbered, Cited = cited, Joined = joined
        };

        Task<T> CountAsync<T>(string sql) where T : struct => db.QuerySingleAsync<T>(new CommandDefinition(sql, commandTimeout: 0, cancellationToken: token));
    }

    internal string[] Problems(Measures? previous)
    {
        var problems = new List<string>();
        foreach (var (source, before) in previous?.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).ToArray() ?? [])
            if (Volumes.GetValueOrDefault(source) is var now && now < before * VolumeKept)
                problems.Add($"La source {source} passe de {before} à {now} lignes.");
        if (Matching?.Value < PrecisionFloor)
            problems.Add($"La précision du rapprochement est de {Matching.Value:P1}, sous le seuil de {PrecisionFloor:P0}.");
        return [.. problems];
    }

    // Tient sur un écran : les sources stables sont comptées, seules celles qui bougent sont nommées.
    internal string Report(Measures? previous, TimeSpan duration)
    {
        var text = new StringBuilder();
        Line("Personnes", People, previous?.People);
        Line("Organismes", Organizations, previous?.Organizations);
        Line("Organismes non identifiés", Unidentified ?? 0, previous?.Unidentified);
        if (Names is { } found && found.Linked + found.Ambiguous + found.Unknown is > 0 and var all)
        {
            Share("rattachés", found.Linked, previous?.Names?.Linked);
            Share("ambigus", found.Ambiguous, previous?.Names?.Ambiguous);
            Share("introuvables", found.Unknown, previous?.Names?.Unknown);

            void Share(string part, long now, long? before) => Line($"  noms {part} ({(double)now / all:P1})", now, before);
        }
        if (Employers is > 0 and var declared)
            Line($"Secteur connu ({(double)(Classified ?? 0) / declared:P1})", Classified ?? 0, previous?.Classified);
        if (Cited is > 0 and var references)
            Line($"Textes cités ({(double)(Joined ?? 0) / references:P1})", Joined ?? 0, previous?.Joined);
        Line("Épisodes", Episodes, previous?.Episodes);
        Line("  confirmés au BODACC", Confirmed ?? 0, previous?.Confirmed);
        Line("  par une délégation seule", Delegated ?? 0, previous?.Delegated);
        Line("Liens", Links ?? 0, previous?.Links);
        text.AppendLine($"{"Fiches par nom distinct",-28}{CardsPerName,12:0.00}   avant : {previous?.CardsPerName.ToString("0.00") ?? "—"}");
        text.AppendLine($"{"Précision",-28}{Matching?.Value.ToString("P2") ?? "non mesurée",12}   avant : {previous?.Matching?.Value.ToString("P2") ?? "—"}");
        text.AppendLine($"{"Rappel",-28}{Matching?.Recall.ToString("P1") ?? "non mesuré",12}   avant : {previous?.Matching?.Recall.ToString("P1") ?? "—"}");
        if (Attached is { } attached)
            text.AppendLine($"{"Rattachements justes",-28}{attached.Share?.ToString("P1") ?? "—",12}   "
                + $"{attached.Answered} réponses sur {attached.Cases}, dont {attached.Unsure} sans avis"
                + (attached.Share < Attachments.Threshold ? $". SOUS LE SEUIL DE {Attachments.Threshold:P0} : ne rien publier de nouveau sur les employeurs" : ""));
        if (Manual is { } manual)
            text.AppendLine($"{"Précision manuelle",-28}{manual.Precision?.ToString("P1") ?? "—",12}   "
                + $"{manual.Answered} réponses sur {manual.Pairs}, dont {manual.Unsure} sans avis");
        if (Appointments is { } acts)
            text.AppendLine($"{"Nominations retrouvées",-28}{acts.Recall.ToString("P1"),12}   {acts.Found} sur {acts.Expected}, moyenne par numéro : {acts.Mean:P1}");
        text.AppendLine($"{"Durée",-28}{duration.ToString(@"hh\:mm\:ss"),12}");
        var sources = Volumes.Keys.Union(previous?.Volumes.Keys ?? []).ToArray();
        var moved = sources.Select(s => (Source: s, Now: Volumes.GetValueOrDefault(s), Before: previous?.Volumes.GetValueOrDefault(s) ?? 0))
            .Where(s => s.Now != s.Before).OrderBy(s => s.Before == 0 ? 1 : (double)s.Now / s.Before).ThenBy(s => s.Source, StringComparer.Ordinal).ToArray();
        text.AppendLine($"Sources : {sources.Length}, dont {moved.Length} avec un volume différent.");
        foreach (var (source, now, before) in moved.Take(10))
            Line("  " + source, now, before);
        if (moved.Length > 10)
            text.AppendLine($"  … et {moved.Length - 10} autre(s), voir core.build.");
        return text.ToString();

        void Line(string name, long now, long? before) =>
            text.AppendLine($"{name,-28}{now,12}   avant : {before?.ToString() ?? "—"}");
    }

    internal string ToJson() => JsonSerializer.Serialize(this, Options);
    internal static Measures? FromJson(string? json) => json is null ? null : JsonSerializer.Deserialize<Measures>(json, Options);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
