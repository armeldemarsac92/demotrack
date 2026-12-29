using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Ce que toutes les pages lisent : une adresse, des épisodes et leurs pièces. Jamais une date de naissance : aucune requête ne touche birth_raw.
internal static class Reads
{
    private const string Live = Database.Live;

    // Une fin « 08/2021 » n'est acquise qu'au dernier jour du mois. Sans fin connue, une fonction vue il y a moins d'un mois est encore exercée.
    private const string State = $"""
        CASE
            WHEN e.ends_on + CASE e.ends_precision WHEN 'year' THEN interval '1 year' WHEN 'month' THEN interval '1 month' ELSE interval '1 day' END <= b.day + 1
                OR e.ends_on IS NULL AND EXISTS (SELECT FROM {Live}.episode_evidence f WHERE f.episode_id = e.id AND 'fin' = ANY (f.proves)) THEN 'terminée'
            WHEN e.starts_on > b.day THEN 'à venir'
            WHEN e.ends_on IS NOT NULL OR e.last_seen >= b.day - 31 THEN 'en cours' ELSE 'fin inconnue' END
        """;

    private const string Held = $"""
        {Live}.episode e JOIN {Live}.person p ON p.id = e.person_id
        CROSS JOIN (SELECT (started_at AT TIME ZONE 'Europe/Paris')::date AS day FROM core.build WHERE state = 'publié') b
        CROSS JOIN LATERAL (SELECT {State} AS state OFFSET 0) s
        """;

    // filter choisit et range les épisodes. Le reste n'est lu que pour ceux qui sont montrés.
    private static string Episodes(string filter) => $"""
        SELECT e.id, e.kind, e.title, e.person_id AS personId, p.name AS person, e.org_id AS orgId, o.name AS org, w.to_id AS employerId, q.name AS employer,
            e.starts_raw AS startsRaw, e.starts_on AS startsOn, e.starts_precision AS startsPrecision,
            e.ends_raw AS endsRaw, e.ends_on AS endsOn, e.ends_precision AS endsPrecision,
            s.state, e.first_seen AS firstSeen, e.last_seen AS seenOn, e.level
        FROM unnest(ARRAY(SELECT e.id FROM {Held} {filter})) WITH ORDINALITY c (id, rank) JOIN ({Held}) ON e.id = c.id
        LEFT JOIN {Live}.org o ON o.id = e.org_id
        LEFT JOIN {Live}.edge w ON w.episode_id = e.id AND w.kind = '{Edges.WorksFor}' LEFT JOIN {Live}.person q ON q.id = w.to_id
        ORDER BY c.rank
        """;

    private const string Signed = "(coalesce(c.attributes->>'signé_le', c.attributes->>'publié_le'))::date";

    internal const string Proofs = $"""
        SELECT v.episode_id AS episodeId, d.url AS file, d.sha256, v.claim_id AS id, v.source, coalesce(v.page, d.url) AS url,
            v.page IS NOT NULL AS exact, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn,
            v.locator, v.excerpt, v.proves, v.level, m.reasons, n.level AS orgLevel, n.reasons AS orgReasons, c.attributes->>'{Sources.JorfSituations.Name}' AS situation, coalesce(c.attributes->>'mesure' = '{Sources.JorfCited.Kind}', false) AS delegated, coalesce(c.attributes ? '{Sources.ConseilDesMinistres.Announced}', false) AS announced,
            t.level AS employerLevel, t.reasons AS employerReasons, CASE WHEN g.locator LIKE '%, signataires' THEN g.excerpt END AS signature,
            CASE WHEN c.attributes->>'mesure' = '{Sources.JorfRows.Appointment}' AND c.starts_on IS NULL THEN {Signed} END AS startSigned,
            CASE WHEN c.attributes->>'mesure' = '{Sources.JorfRows.Departure}' AND c.ends_on IS NULL THEN {Signed} END AS endSigned
        FROM {Live}.episode_evidence v JOIN core.document d ON d.id = v.document_id
        LEFT JOIN core.claim c ON c.id = v.claim_id LEFT JOIN {Live}.person_member m ON v.level = 'probable' AND m.mention_id = c.person_id
        LEFT JOIN {Live}.org_member n ON n.mention_id = c.org_id
        LEFT JOIN {Live}.person_member t ON t.mention_id = c.other_person_id LEFT JOIN core.person_mention g ON g.id = t.mention_id
        """;

    // Dapper rend un tableau de PostgreSQL sous le type Array.
    private sealed record EpisodeRow(Guid Id, string Kind, string Title, Guid PersonId, string Person, Guid? OrgId, string? Org,
        Guid? EmployerId, string? Employer, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision,
        string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision, string State, DateOnly FirstSeen, DateOnly SeenOn, string Level);
    internal sealed record ProofRow(Guid EpisodeId, string File, string Sha256, Guid Id, string Source, string Url, bool Exact, string License, DateOnly? EditionOn,
        DateOnly CheckedOn, string Locator, string Excerpt, Array Proves, string Level, Array? Reasons, string? OrgLevel, Array? OrgReasons, string? Situation, bool Delegated, bool Announced, string? EmployerLevel, Array? EmployerReasons, string? Signature, DateOnly? StartSigned, DateOnly? EndSigned)
    {
        internal ProofShown Shown => new(Id, Source, Url, Exact, License, EditionOn, CheckedOn, Locator, Excerpt, (string[])Proves, Level)
        {
            Reasons = (string[]?)Reasons, Signature = Signature, StartSigned = StartSigned, EndSigned = EndSigned
        };
    }

    // La fiche actuelle, même quand l'adresse demandée est une ancienne.
    internal static Task<Guid?> CurrentAsync(NpgsqlConnection db, string kind, Guid id, CancellationToken token) => db.ExecuteScalarAsync<Guid?>(new CommandDefinition($"""
        SELECT id FROM {Live}.{kind} WHERE id = @id UNION ALL SELECT {kind}_id FROM {Live}.{kind}_redirect WHERE old_id = @id LIMIT 1
        """, new { id }, cancellationToken: token));

    // La fonction exercée en dernier par chaque personne. Un groupe parlementaire ou une participation ne dit pas qui elle est.
    internal static async Task<Dictionary<Guid, EpisodeShown>> LatestAsync(NpgsqlConnection db, Guid[] people, CancellationToken token) =>
        (await EpisodesAsync(db, $"""
            WHERE e.id IN (SELECT DISTINCT ON (person_id) id FROM {Live}.episode WHERE person_id = ANY(@people)
                ORDER BY person_id, kind IN ('fonction parlementaire', 'participation financière'), coalesce(ends_on, last_seen) DESC, starts_on DESC NULLS LAST, id)
            """, new { people }, token)).ToDictionary(e => e.Person.Id);

    internal static async Task<EpisodeShown[]> EpisodesAsync(NpgsqlConnection db, string filter, object parameters, CancellationToken token)
    {
        var rows = (await db.QueryAsync<EpisodeRow>(new CommandDefinition(Episodes(filter), parameters, cancellationToken: token))).ToArray();
        var proofs = (await db.QueryAsync<ProofRow>(new CommandDefinition($"{Proofs} WHERE v.episode_id = ANY (@ids) ORDER BY v.source, d.published_on DESC NULLS LAST, v.claim_id",
            new { ids = rows.Select(r => r.Id).ToArray() }, cancellationToken: token))).ToLookup(p => p.EpisodeId);
        return [.. rows.Select(r => new EpisodeShown(r.Id, r.Kind, r.Title, new(r.PersonId, r.Person), Refer(r.OrgId, r.Org), Refer(r.EmployerId, r.Employer),
            Date(r.StartsRaw, r.StartsOn, r.StartsPrecision), Date(r.EndsRaw, r.EndsOn, r.EndsPrecision), r.State,
            r.FirstSeen, r.SeenOn, r.Level, [.. proofs[r.Id].Select(p => p.Shown)])
            {
                // Une seule pièce qui l'identifie suffit à l'établir.
                OrganizationReasons = Why(proofs[r.Id].Select(p => (p.OrgLevel, p.OrgReasons))), EmployerReasons = Why(proofs[r.Id].Select(p => (p.EmployerLevel, p.EmployerReasons))),
                // Sans nomination publiée, la fiche dit ce qui montre la personne à ce poste.
                Situations = proofs[r.Id].Any() && proofs[r.Id].All(p => p.Delegated) ? ["connu par une délégation de signature"]
                    : [.. proofs[r.Id].Select(p => p.Situation).OfType<string>().Distinct(), .. proofs[r.Id].Any() && proofs[r.Id].All(p => p.Announced) ? ["annoncée"] : Array.Empty<string>(),
                        .. Declared.Only(proofs[r.Id].Select(p => p.Shown)) ? [Declared.Situation] : Array.Empty<string>()]
            })];

        static string[]? Why(IEnumerable<(string? Level, Array? Reasons)> cited) => cited.Any(c => c.Level == "établi") ? null : (string[]?)cited.FirstOrDefault(c => c.Level is not null).Reasons;
    }

    internal static Reference? Refer(Guid? id, string? name) => id is { } known ? new(known, name!) : null;
    internal static DateShown? Date(string? raw, DateOnly? on, string? precision) => on is { } day ? new(raw, day, precision!) : null;
}
