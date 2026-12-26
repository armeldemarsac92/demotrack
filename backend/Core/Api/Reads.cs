using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

internal sealed record DateShown(string? Raw, DateOnly On, string Precision);
internal sealed record Reference(Guid Id, string Name);
internal sealed record GroupShown(Guid Id, string Name, Guid Proof);
// Un lien entre deux organismes, avec les faits qui l'attestent : chacun ouvre sa pièce.
internal sealed record LinkShown(Guid Id, string Name, Guid[] Proofs);
// Un rattachement que la source ne donne plus, avec la dernière date où elle le donnait.
internal sealed record FormerLink(Guid Id, string Name, Guid[] Proofs, DateOnly SeenOn);
// Id : la mention du répertoire, qui ouvre sa pièce.
internal sealed record Registered(Guid Id, string Number, DateOnly? Created, DateOnly? Closed);
internal sealed record FormerName(Guid Id, string Name, DateOnly? From, DateOnly Until);
internal sealed record Succession(Guid Id, string Name, Guid[] Proofs, DateOnly On);
// Proofs : les mentions qui donnent la première et la dernière date.
internal sealed record Presence(DateOnly From, DateOnly To, bool Current, Guid[] Proofs);

// La pièce d'un fait. Url mène à la page exacte quand le producteur en a une, sinon au fichier.
internal sealed record ProofShown(Guid Id, string Source, string Url, bool Exact, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string Excerpt,
    string[] Proves, string Level)
{
    // Pourquoi cette pièce est rattachée à cette personne, quand ce n'est que probable.
    public string[]? Reasons { get; init; }
}

// State : en cours, terminée, à venir ou fin inconnue. FirstSeen et SeenOn : la première et la dernière date où une pièce dit la fonction exercée.
internal sealed record EpisodeShown(Guid Id, string Kind, string Title, Reference Person, Reference? Organization, Reference? Employer, DateShown? Start, DateShown? End,
    string State, DateOnly FirstSeen, DateOnly SeenOn, string Level, ProofShown[] Proofs)
{
    // Pourquoi l'organisme cité est rattaché à cette fiche, quand ce n'est que probable : souvent son seul nom.
    public string[]? OrganizationReasons { get; init; }
}

internal sealed record MatchShown(string Source, string Name, string Level, string[] Reasons);
internal sealed record HomonymShown(Guid Id, string Name, EpisodeShown? Latest);
internal sealed record PersonShown(Guid Id, string Name, string GivenNames, string FamilyName, string? UsageName, string Level, bool Overridden,
    MatchShown[] Matches, HomonymShown[] Homonyms, bool Votes, bool Amendments, bool Questions, bool Presences, bool Colleagues, RecusalShown[] Recusals, EpisodeShown[] Episodes);
// Un sujet dont un ministre s'est écarté par décret. Ended : le décret qui y a mis fin.
internal sealed record RecusalShown(Guid Id, string Title, string Office, string Text, DateShown? Signed, DateShown? End, string? Ended, string Url, string? Missing);
// Une administration placée sous l'autorité d'un ministre, et chaque décret qui le dit.
internal sealed record Authority(Guid Id, string Name, Succession[] Acts);
// Ce qu'un texte a changé à cet organisme : création, suppression, remplacement ou rattachement. Newer : cet organisme est le nouveau service, ou celui qui est rattaché.
// Effective : On est la date d'effet écrite dans le texte. Sinon c'est celle de sa publication.
internal sealed record MoveShown(string Kind, bool Newer, Reference? Other, DateOnly On, bool Effective, string Act, Guid Proof);
internal sealed record OrganizationShown(Guid Id, string Name, string? Kind, string? Sector, string? SectorLevel, string? SectorReason, Guid? SectorProof, string? Siren, string? SirenLevel, Guid? SirenProof, Reference[] SameLegalUnit, bool Identified, bool Overridden, string[] Names,
    LinkShown[] Parents, LinkShown[] Children, FormerLink[] FormerParents, FormerLink[] FormerChildren, Registered? Association, FormerName[] FormerNames, Succession[] Replaces, Succession[] ReplacedBy, Authority[] Under, Authority[] Over, MoveShown[] Moves, Presence? Listed, long Total, EpisodeShown[] Episodes);
// File et Sha256 : le fichier lu, que le repère situe. Son empreinte prouve qu'il n'a pas changé.
// Elle atteste une fonction, un lien entre deux organismes, un changement de nom ou l'inscription d'une association.
internal sealed record EvidenceShown(ProofShown Proof, string File, string Sha256, EpisodeShown? Episode, StatementShown? Statement)
{
    public RenamingShown? Renaming { get; init; }
    public RegistrationShown? Registration { get; init; }
    public ListingShown? Listing { get; init; }
    public ActivityShown? Activity { get; init; }
}
// Une activité, telle que sa ligne la montre.
// Person et Role : quand la pièce vise la ligne d'une personne, comme une présence à une réunion.
internal sealed record ActivityShown(Guid Id, string Kind, string Title, DateShown? Date, Reference? Person, string? Role);
// Un organisme inscrit dans un référentiel. First : la première édition lue où cette inscription figure, si ce n'est pas la pièce elle-même.
internal sealed record ListingShown(Reference Organization, string Label, string? Siren, DateOnly From, DateOnly To, EditionShown? First, bool Namesake);
internal sealed record EditionShown(DateOnly On, string File, string Sha256);
internal sealed record RegistrationShown(Reference Organization, Registered Association);
internal sealed record RenamingShown(string Name, string Next, DateOnly Until);
internal sealed record StatementShown(string Kind, Reference From, Reference To, DateOnly? Start);

// Ce que le site lit. Jamais une date de naissance : aucune requête ne touche birth_raw.
internal static class Reads
{
    private const string Live = Database.Live;
    internal const int PageSize = 100;

    // Une ligne vue il y a moins d'un mois est encore d'actualité.
    private const string Recent = "(SELECT (started_at AT TIME ZONE 'Europe/Paris')::date - 31 FROM core.build WHERE state = 'publié')";

    // Une fin « 08/2021 » n'est acquise qu'au dernier jour du mois. Sans fin connue, une fonction vue il y a moins d'un mois est encore exercée.
    private const string State = $"""
        CASE WHEN e.ends_on + CASE e.ends_precision WHEN 'year' THEN interval '1 year' WHEN 'month' THEN interval '1 month' ELSE interval '1 day' END <= b.day + 1 OR e.ends_on IS NULL AND EXISTS (SELECT FROM {Live}.episode_evidence f WHERE f.episode_id = e.id AND 'fin' = ANY (f.proves)) THEN 'terminée'
            WHEN e.starts_on > b.day THEN 'à venir' WHEN e.ends_on IS NOT NULL OR e.last_seen >= b.day - 31 THEN 'en cours' ELSE 'fin inconnue' END
        """;

    private const string Episodes = $"""
        SELECT e.id, e.kind, e.title, e.person_id AS personId, p.name AS person, e.org_id AS orgId, o.name AS org, w.to_id AS employerId, q.name AS employer,
            e.starts_raw AS startsRaw, e.starts_on AS startsOn, e.starts_precision AS startsPrecision, e.ends_raw AS endsRaw, e.ends_on AS endsOn, e.ends_precision AS endsPrecision,
            s.state, e.first_seen AS firstSeen, e.last_seen AS seenOn, e.level
        FROM {Live}.episode e JOIN {Live}.person p ON p.id = e.person_id LEFT JOIN {Live}.org o ON o.id = e.org_id
        LEFT JOIN {Live}.edge w ON w.episode_id = e.id AND w.kind = 'travaille pour' LEFT JOIN {Live}.person q ON q.id = w.to_id
        CROSS JOIN (SELECT (started_at AT TIME ZONE 'Europe/Paris')::date AS day FROM core.build WHERE state = 'publié') b
        CROSS JOIN LATERAL (SELECT {State} AS state OFFSET 0) s
        """;

    private const string Registrations = $"""
        SELECT DISTINCT ON (m.identifiers->0->>'value') m.id, m.identifiers->0->>'value' AS number, (m.attributes->>'{Associations.Created}')::date AS created, (m.attributes->>'{Organizations.Closed}')::date AS closed
        FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
        """;
    // Une dissolution ajoute une ligne à l'historique : la dernière édition dit l'état du numéro.
    private const string LatestEdition = "ORDER BY m.identifiers->0->>'value', m.last_seen DESC, m.first_seen DESC, m.id";

    private const string Proofs = $"""
        SELECT v.episode_id AS episodeId, d.url AS file, d.sha256, v.claim_id AS id, v.source, coalesce(v.page, d.url) AS url, v.page IS NOT NULL AS exact, d.license, d.published_on AS editionOn,
            (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, v.locator, v.excerpt, v.proves, v.level, m.reasons, n.level AS orgLevel, n.reasons AS orgReasons
        FROM {Live}.episode_evidence v JOIN core.document d ON d.id = v.document_id
        LEFT JOIN core.claim c ON c.id = v.claim_id LEFT JOIN {Live}.person_member m ON v.level = 'probable' AND m.mention_id = c.person_id
        LEFT JOIN {Live}.org_member n ON n.mention_id = c.org_id
        """;

    // Dapper rend un tableau de PostgreSQL sous le type Array.
    private sealed record EpisodeRow(Guid Id, string Kind, string Title, Guid PersonId, string Person, Guid? OrgId, string? Org, Guid? EmployerId, string? Employer,
        string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision, string State, DateOnly FirstSeen, DateOnly SeenOn, string Level);
    private sealed record ProofRow(Guid EpisodeId, string File, string Sha256, Guid Id, string Source, string Url, bool Exact, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator,
        string Excerpt, Array Proves, string Level, Array? Reasons, string? OrgLevel, Array? OrgReasons)
    {
        internal ProofShown Shown => new(Id, Source, Url, Exact, License, EditionOn, CheckedOn, Locator, Excerpt, (string[])Proves, Level) { Reasons = (string[]?)Reasons };
    }
    private sealed record LinkRow(string File, string Sha256, string Source, string? Page, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string Excerpt,
        string Kind, Guid FromId, string From, Guid ToId, string To, DateOnly? StartsOn, DateOnly? EndsOn, string? Label, string? Next);
    private sealed record ActivityRow(string File, string Sha256, string Source, string? Page, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string Excerpt, string Kind, string Title,
        string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, Guid Id, string? Role, Guid? PersonId, string? Person);
    private sealed record ListingRow(string File, string Sha256, string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string Excerpt, string Level, bool Namesake, Guid OrgId, string Org,
        string Label, string? Siren, DateOnly From, DateOnly To, string? FirstFile, string? FirstSha256);
    private sealed record RecusalRow(Guid Id, string Title, string Office, string Text, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision, string? Ended, string Url, string? Missing);
    private sealed record PersonRow(string Name, string GivenNames, string FamilyName, string? UsageName, string Level, bool Overridden);
    private sealed record OrgRow(string Name, string? Kind, string? Sector, string? SectorLevel, string? SectorReason, Guid? SectorProof, string? Siren, bool Identified, bool Overridden, bool Deduced, long Total, Array? Names);

    // La fiche actuelle, même quand l'adresse demandée est une ancienne.
    internal static Task<Guid?> CurrentAsync(NpgsqlConnection db, string kind, Guid id, CancellationToken token) => db.ExecuteScalarAsync<Guid?>(new CommandDefinition($"""
        SELECT id FROM {Live}.{kind} WHERE id = @id UNION ALL SELECT {kind}_id FROM {Live}.{kind}_redirect WHERE old_id = @id LIMIT 1
        """, new { id }, cancellationToken: token));

    internal static async Task<PersonShown?> PersonAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var person = await db.QuerySingleAsync<PersonRow>(new CommandDefinition($"SELECT name, given_names AS givenNames, family_name AS familyName, usage_name AS usageName, level, overridden FROM {Live}.person WHERE id = @id",
            new { id }, cancellationToken: token));
        var matches = await db.QueryAsync<(string, string, string, string[])>(new CommandDefinition($"""
            SELECT DISTINCT m.source, p.raw_name, m.level, m.reasons FROM {Live}.person_member m JOIN core.person_mention p ON p.id = m.mention_id
            WHERE m.person_id = @id AND cardinality(m.reasons) > 0 ORDER BY m.level DESC, 1, 2, 4
            """, new { id }, cancellationToken: token));
        var homonyms = (await db.QueryAsync<Reference>(new CommandDefinition($"""
            SELECT p.id, p.name FROM {Live}.edge e JOIN {Live}.person p ON p.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = 'homonyme possible' AND (e.from_id = @id OR e.to_id = @id) ORDER BY e.score DESC, p.id
            """, new { id }, cancellationToken: token))).ToArray();
        var latest = await LatestAsync(db, [.. homonyms.Select(h => h.Id)], token);
        var (votes, amendments, questions, presences, colleagues) = await db.QuerySingleAsync<(bool, bool, bool, bool, bool)>(new CommandDefinition($"""
            SELECT {Any($"'{ScrutinsAssemblee.Voter}'")}, {Any($"'{AmendementsAssemblee.Author}', '{AmendementsAssemblee.Cosigner}'")}, {Any($"'{QuestionsAssemblee.Asker}'")}, {Any($"'{Participation.Present}', '{Participation.Excused}', '{Participation.Absent}'")}, {Colleagues.Any}
            """, new { id }, cancellationToken: token));
        return new(id, person.Name, person.GivenNames, person.FamilyName, person.UsageName, person.Level, person.Overridden,
            [.. matches.Select(m => new MatchShown(m.Item1, m.Item2, m.Item3, m.Item4))], [.. homonyms.Select(h => new HomonymShown(h.Id, h.Name, latest.GetValueOrDefault(h.Id)))], votes, amendments, questions, presences, colleagues,
            [.. (await db.QueryAsync<RecusalRow>(new CommandDefinition($"""
                SELECT a.id, a.title, t.value AS office, a.excerpt AS text, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.ends_raw AS endsRaw, a.ends_on AS endsOn, a.ends_precision AS endsPrecision,
                    a.details->>'fin' AS ended, a.details->>'page' AS url, a.details->>'sans_article' AS missing
                FROM ({Votes.Taken($"'{Deports.Minister}'")}) t JOIN core.activity a ON a.id = t.activity_id ORDER BY a.starts_on DESC, a.record_key DESC
                """, new { id }, cancellationToken: token))).Select(r => new RecusalShown(r.Id, r.Title, r.Office, r.Text, Date(r.StartsRaw, r.StartsOn, r.StartsPrecision), Date(r.EndsRaw, r.EndsOn, r.EndsPrecision), r.Ended, r.Url, r.Missing))],
            await EpisodesAsync(db, "WHERE e.person_id = @id ORDER BY coalesce(e.starts_on, e.last_seen) DESC, e.title, e.id", new { id }, token));

        static string Any(string roles) => $"EXISTS (SELECT FROM core.participation t WHERE t.person_id = ANY (ARRAY(SELECT mention_id FROM {Live}.person_member WHERE person_id = @id)) AND t.role IN ({roles}) AND t.{Ballots.Published})";
    }

    // La fonction exercée en dernier par chaque personne. Un groupe parlementaire ou une participation ne dit pas qui elle est.
    internal static async Task<Dictionary<Guid, EpisodeShown>> LatestAsync(NpgsqlConnection db, Guid[] people, CancellationToken token) =>
        (await EpisodesAsync(db, $"""
            WHERE e.id IN (SELECT DISTINCT ON (person_id) id FROM {Live}.episode WHERE person_id = ANY(@people)
                ORDER BY person_id, kind IN ('fonction parlementaire', 'participation financière'), coalesce(ends_on, last_seen) DESC, starts_on DESC NULLS LAST, id)
            """, new { people }, token)).ToDictionary(e => e.Person.Id);

    // Les personnes en fonction d'abord, une présidence avant les membres : l'intitulé le plus rare, puis le plus court, passe devant. Puis les plus récentes.
    internal static async Task<OrganizationShown?> OrganizationAsync(NpgsqlConnection db, Guid asked, int page, CancellationToken token)
    {
        if (await CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var org = await db.QuerySingleAsync<OrgRow>(new CommandDefinition($"""
            SELECT name, kind, sector, sector_level AS SectorLevel, sector_reason AS SectorReason, sector_proof AS SectorProof, siren, identified, overridden,
                NOT EXISTS (SELECT FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
                    WHERE k.org_id = @id AND m.label <> '' AND jsonb_path_exists(m.identifiers, '$[*] ? (@.authority == "siren" || @.authority == "insee:COMM")') AND NOT m.attributes ? '{Organizations.Asked}') AS deduced, (SELECT count(*) FROM {Live}.episode WHERE org_id = @id) AS total,
                (SELECT array_agg(DISTINCT m.label) FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id WHERE k.org_id = @id AND m.label <> '') AS names
            FROM {Live}.org WHERE id = @id
            """, new { id }, cancellationToken: token));
        // Un lien lu dans plusieurs pièces en a une par période : la fiche montre la dernière.
        static string Last(string edge) => $"NOT EXISTS (SELECT FROM {Live}.edge n WHERE n.from_id = {edge}.from_id AND n.to_id = {edge}.to_id AND n.kind = {edge}.kind AND (n.last_seen, n.claim_id) > ({edge}.last_seen, {edge}.claim_id))";
        // Le ministère des anciennes éditions ne sert que si aucun rattachement plus fin n'est connu.
        var links = (await db.QueryAsync<(bool Parent, Guid Id, string Name, DateOnly SeenOn, bool Current, Guid Proof)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, e.last_seen, e.last_seen >= {Recent}, e.claim_id FROM {Live}.edge e JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE (e.kind IN ('rattachement', 'classement') OR e.kind = 'ministère' AND NOT EXISTS (SELECT FROM {Live}.edge d WHERE d.from_id = e.from_id AND d.kind IN ('rattachement', 'classement')))
                AND (e.from_id = @id OR e.to_id = @id) AND {Last("e")}
            -- Un programme budgétaire ou une catégorie n'est pas une tutelle : le ministère qui les porte l'est.
            UNION SELECT true, o.id, o.name, least(e.last_seen, f.last_seen), least(e.last_seen, f.last_seen) >= {Recent}, proof FROM {Live}.edge e
                JOIN {Live}.org p ON p.id = e.to_id AND p.kind IN ('{Operateurs.Kind}', '{Operateurs.Category.Replace("'", "''")}') JOIN {Live}.edge f ON f.from_id = p.id AND f.kind = 'rattachement' JOIN {Live}.org o ON o.id = f.to_id
                CROSS JOIN LATERAL unnest(ARRAY[e.claim_id, f.claim_id]) proof
            WHERE e.from_id = @id AND e.kind = 'rattachement' AND {Last("e")} AND {Last("f")} ORDER BY 3, 2
            """, new { id }, cancellationToken: token))).ToArray();
        var successions = (await db.QueryAsync<(bool Newer, Guid Id, string Name, DateOnly On, Guid Proof)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, e.starts_on, e.claim_id FROM {Live}.edge e JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = 'succession' AND @id IN (e.from_id, e.to_id) ORDER BY e.starts_on DESC, o.name, o.id
            """, new { id }, cancellationToken: token))).ToArray();
        var authorities = (await db.QueryAsync<(bool Under, Guid Id, string Name, DateOnly On, string Act, Guid Proof)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, (c.attributes->>'publié_le')::date, c.attributes->>'acte', e.claim_id FROM {Live}.edge e JOIN core.claim c ON c.id = e.claim_id
                JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = '{JorfPowers.Kind}' AND @id IN (e.from_id, e.to_id) ORDER BY 4 DESC, o.name, o.id, e.claim_id
            """, new { id }, cancellationToken: token))).ToArray();
        var moves = (await db.QueryAsync<(string Kind, bool Newer, Guid Other, string Name, DateOnly On, bool Effective, string Act, Guid Proof)>(new CommandDefinition($"""
            SELECT e.kind, e.from_id = @id, o.id, o.name, e.starts_on, c.attributes->>'{JorfMoves.Written}' = 'oui', c.attributes->>'acte', e.claim_id FROM {Live}.edge e JOIN core.claim c ON c.id = e.claim_id
                JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = ANY (@kinds) AND (e.from_id = @id OR e.to_id = @id AND e.kind = '{JorfMoves.Replacement}') ORDER BY e.starts_on DESC, e.kind, o.name, e.claim_id
            """, new { id, kinds = JorfMoves.Kinds }, cancellationToken: token))).ToArray();
        // Le répertoire des associations, quand un seul numéro est rattaché.
        var associations = (await db.QueryAsync<Registered>(new CommandDefinition($"{Registrations} WHERE k.org_id = @id AND m.source = 'associations' {LatestEdition} LIMIT 2",
            new { id }, cancellationToken: token))).ToArray();
        var association = associations is [var one] ? one : null;
        var renamings = await db.QueryAsync<FormerName>(new CommandDefinition($"""
            SELECT claim_id AS id, label AS name, starts_on AS "from", ends_on AS until FROM {Live}.edge WHERE kind = '{SireneHistorique.Renaming}' AND from_id = @id ORDER BY ends_on DESC, id
            """, new { id }, cancellationToken: token));
        // Un service de l'annuaire : la première et la dernière édition où il figure.
        var listed = await db.QuerySingleAsync<(DateOnly? From, DateOnly? To, bool Current, Guid? First, Guid? Last)>(new CommandDefinition($"""
            SELECT min(m.first_seen), max(m.last_seen), coalesce(max(m.last_seen) >= {Recent}, false), (array_agg(m.id ORDER BY m.first_seen, m.last_seen DESC, m.id))[1], (array_agg(m.id ORDER BY m.last_seen DESC, m.first_seen, m.id))[1] FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
            WHERE k.org_id = @id AND jsonb_path_exists(m.identifiers, '$[*] ? (@.authority == "dila")')
            """, new { id }, cancellationToken: token));
        var sirenProof = org.Siren is null ? null : await db.ExecuteScalarAsync<Guid?>(new CommandDefinition($"""
            SELECT m.id FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
            WHERE k.org_id = @id AND m.label <> '' AND m.identifiers @> jsonb_build_array(jsonb_build_object('authority', 'siren', 'value', @Siren::text)) ORDER BY m.last_seen DESC, m.id LIMIT 1
            """, new { id, org.Siren }, cancellationToken: token));
        var same = org.Siren is null ? [] : await db.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            $"SELECT id, name FROM {Live}.org WHERE siren = @Siren AND id <> @id ORDER BY name, id LIMIT {PageSize}", new { org.Siren, id }, cancellationToken: token));
        return new(id, org.Name, org.Kind, org.Sector, org.SectorLevel, org.SectorReason, org.SectorProof, org.Siren, org.Siren is null ? null : org.Deduced ? "probable" : "établi", sirenProof, [.. same.Select(s => new Reference(s.Id, s.Name))], org.Identified, org.Overridden, (string[]?)org.Names ?? [],
            Links(true), Links(false),
            Former(true), Former(false), association, [.. renamings], Successors(true), Successors(false), Powers(true), Powers(false), [.. moves.Select(m => new MoveShown(m.Kind, m.Newer, m.Other == id ? null : new(m.Other, m.Name), m.On, m.Effective, m.Act, m.Proof))], listed is ({ } from, { } to, var current, { } first, { } last) ? new(from, to, current, [.. new[] { first, last }.Distinct()]) : null, org.Total,
            await EpisodesAsync(db, $"""
                WHERE e.org_id = @id ORDER BY s.state NOT IN ('en cours', 'à venir'),
                    CASE WHEN s.state IN ('en cours', 'à venir') THEN count(*) OVER (PARTITION BY s.state IN ('en cours', 'à venir'), lower(e.title)) END,
                    CASE WHEN s.state IN ('en cours', 'à venir') THEN length(e.title) END, coalesce(e.starts_on, e.last_seen) DESC, p.family_name, e.id
                LIMIT {PageSize} OFFSET @skip
                """, new { id, skip = (long)(page - 1) * PageSize }, token));

        Authority[] Powers(bool under) => [.. authorities.Where(a => a.Under == under).GroupBy(a => (a.Id, a.Name)).Select(a => new Authority(a.Key.Id, a.Key.Name, [.. a.Select(x => new Succession(x.Id, x.Act, [x.Proof], x.On))]))];
        Succession[] Successors(bool newer) => [.. successions.Where(s => s.Newer == newer).GroupBy(s => (s.Id, s.Name, s.On)).Select(s => new Succession(s.Key.Id, s.Key.Name, [.. s.Select(x => x.Proof).Distinct()], s.Key.On))];
        LinkShown[] Links(bool parent) => [.. links.Where(l => l.Parent == parent && l.Current).GroupBy(l => (l.Id, l.Name)).Select(l => new LinkShown(l.Key.Id, l.Key.Name, [.. l.Select(x => x.Proof).Distinct()]))];
        FormerLink[] Former(bool parent) => [.. links.Where(l => l.Parent == parent && !l.Current).GroupBy(l => (l.Id, l.Name)).Where(l => !links.Any(x => x.Parent == parent && x.Current && x.Id == l.Key.Id))
            .Select(l => new FormerLink(l.Key.Id, l.Key.Name, [.. l.Select(x => x.Proof).Distinct()], l.Max(x => x.SeenOn))).OrderByDescending(l => l.SeenOn)];
    }

    // La pièce seule, avec le fait qu'elle atteste. Vide quand elle a été retirée ou remplacée.
    internal static async Task<EvidenceShown?> EvidenceAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<ProofRow>(new CommandDefinition($"{Proofs} WHERE v.claim_id = @id ORDER BY v.episode_id LIMIT 1", new { id }, cancellationToken: token));
        if (row is not null)
            return new(row.Shown, row.File, row.Sha256, (await EpisodesAsync(db, "WHERE e.id = @episode", new { episode = row.EpisodeId }, token))[0], null);
        var link = await db.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, e.source, c.attributes->>'page' AS page, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn,
                e.locator, e.excerpt, e.kind, e.from_id AS fromId, a.name AS "from", e.to_id AS toId, b.name AS "to", CASE WHEN c.attributes->>'{JorfMoves.Written}' IS DISTINCT FROM 'non' THEN e.starts_on END AS startsOn, e.ends_on AS endsOn, e.label, c.attributes->>'nom_suivant' AS next
            FROM {Live}.edge e JOIN core.document d ON d.id = e.document_id JOIN {Live}.org a ON a.id = e.from_id JOIN {Live}.org b ON b.id = e.to_id
            LEFT JOIN core.claim c ON c.id = e.claim_id WHERE e.claim_id = @id ORDER BY e.id LIMIT 1
            """, new { id }, cancellationToken: token));
        if (link is null)
            return await RegistrationAsync(db, id, token) ?? await ListingAsync(db, id, token) ?? await ActivityAsync(db, id, token);
        // Un ancien nom relie une fiche à elle-même.
        return link.Next is { } next && link.FromId == link.ToId ? new(Proof(link, "ancien nom"), link.File, link.Sha256, null, null) { Renaming = new(link.Label!, next, link.EndsOn!.Value) }
            : new(Proof(link, "lien"), link.File, link.Sha256, null, new(link.Kind, new(link.FromId, link.From), new(link.ToId, link.To), link.StartsOn));

        ProofShown Proof(LinkRow row, string proves) => new(id, row.Source, row.Page ?? row.File, row.Page is not null, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, [proves], "établi");
    }

    private static async Task<EvidenceShown?> RegistrationAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, m.source, NULL::text AS page, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, m.locator, m.excerpt,
                'inscription' AS kind, o.id AS fromId, o.name AS "from", o.id AS toId, o.name AS "to", NULL::date AS startsOn, NULL::date AS endsOn, NULL::text AS label, NULL::text AS next
            FROM {Live}.org_member k JOIN {Live}.org o ON o.id = k.org_id JOIN core.org_mention m ON m.id = k.mention_id JOIN core.document d ON d.id = m.document_id
            WHERE m.id = @id AND m.source = 'associations'
            """, new { id }, cancellationToken: token));
        return row is null ? null : new(new(id, row.Source, row.File, false, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, ["inscription"], "probable"), row.File, row.Sha256, null, null)
        {
            Registration = new(new(row.FromId, row.From), await db.QuerySingleAsync<Registered>(new CommandDefinition($"{Registrations} WHERE m.id = @id", new { id }, cancellationToken: token)))
        };
    }

    // L'inscription d'un organisme dans un référentiel : elle porte un identifiant officiel. Une simple citation n'en est pas une.
    private static async Task<EvidenceShown?> ListingAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<ListingRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, m.source, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, m.locator, m.excerpt, k.level, k.namesake, o.id AS orgId, o.name AS org,
                m.label, jsonb_path_query_first(m.identifiers, '$[*] ? (@.authority == "siren").value') #>> ARRAY[]::text[] AS siren, m.first_seen AS "from", m.last_seen AS "to", f.url AS firstFile, f.sha256 AS firstSha256
            FROM (SELECT mention_id, org_id, level, false AS namesake FROM {Live}.org_member WHERE mention_id = @id
                UNION ALL SELECT sector_proof, id, 'probable', true FROM {Live}.org WHERE sector_proof = @id ORDER BY namesake, org_id LIMIT 1) k
            JOIN {Live}.org o ON o.id = k.org_id JOIN core.org_mention m ON m.id = k.mention_id JOIN core.document d ON d.id = m.document_id
            LEFT JOIN LATERAL (SELECT url, sha256 FROM core.document WHERE source = m.source AND published_on = m.first_seen AND id <> d.id ORDER BY fetched_at DESC, id LIMIT 1) f ON m.first_seen < m.last_seen
            WHERE m.id = @id AND m.label <> '' AND m.identifiers <> '[]'
            """, new { id }, cancellationToken: token));
        return row is null ? null : new(new(id, row.Source, row.File, false, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, ["inscription"], row.Level), row.File, row.Sha256, null, null)
        {
            Listing = new(new(row.OrgId, row.Org), row.Label, row.Siren, row.From, row.To, row.FirstFile is null ? null : new(row.From, row.FirstFile, row.FirstSha256!), row.Namesake)
        };
    }

    // Une activité, de n'importe quel type, ou la part qu'y prend une personne : le fichier qui la porte, et non le dernier de sa source.
    private static async Task<EvidenceShown?> ActivityAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<ActivityRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, a.source, a.details->>'page' AS page, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, coalesce(t.locator, a.locator) AS locator, a.excerpt,
                a.kind, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.id, t.role, p.id AS personId, p.name AS person
            FROM (SELECT * FROM core.activity WHERE {Ballots.Published}) a LEFT JOIN (SELECT * FROM core.participation WHERE id = @id AND {Ballots.Published}) t ON t.activity_id = a.id
                LEFT JOIN {Live}.person_member k ON k.mention_id = t.person_id LEFT JOIN {Live}.person p ON p.id = k.person_id
            JOIN core.document d ON d.id = coalesce(t.document_id, a.document_id) WHERE a.id = coalesce((SELECT activity_id FROM core.participation WHERE id = @id), @id) AND (a.id = @id OR p.id IS NOT NULL)
            """, new { id }, cancellationToken: token));
        return row is null ? null : new(new(id, row.Source, row.Page ?? row.File, row.Page is not null, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, [row.Kind], "établi"), row.File, row.Sha256, null, null)
        {
            Activity = new(row.Id, row.Kind, row.Title, Date(row.StartsRaw, row.StartsOn, row.StartsPrecision), Refer(row.PersonId, row.Person), row.Role)
        };
    }

    internal static async Task<EpisodeShown[]> EpisodesAsync(NpgsqlConnection db, string filter, object parameters, CancellationToken token)
    {
        var rows = (await db.QueryAsync<EpisodeRow>(new CommandDefinition($"{Episodes} {filter}", parameters, cancellationToken: token))).ToArray();
        var proofs = (await db.QueryAsync<ProofRow>(new CommandDefinition($"{Proofs} WHERE v.episode_id = ANY (@ids) ORDER BY v.source, d.published_on DESC NULLS LAST, v.claim_id",
            new { ids = rows.Select(r => r.Id).ToArray() }, cancellationToken: token))).ToLookup(p => p.EpisodeId);
        return [.. rows.Select(r => new EpisodeShown(r.Id, r.Kind, r.Title, new(r.PersonId, r.Person), Refer(r.OrgId, r.Org), Refer(r.EmployerId, r.Employer),
            Date(r.StartsRaw, r.StartsOn, r.StartsPrecision), Date(r.EndsRaw, r.EndsOn, r.EndsPrecision), r.State, r.FirstSeen, r.SeenOn, r.Level, [.. proofs[r.Id].Select(p => p.Shown)])
            {
                // Une seule pièce qui l'identifie suffit à l'établir.
                OrganizationReasons = proofs[r.Id].Any(p => p.OrgLevel == "établi") ? null : (string[]?)proofs[r.Id].FirstOrDefault(p => p.OrgLevel is not null)?.OrgReasons
            })];
    }

    private static Reference? Refer(Guid? id, string? name) => id is { } known ? new(known, name!) : null;
    private static DateShown? Date(string? raw, DateOnly? on, string? precision) => on is { } day ? new(raw, day, precision!) : null;
}
