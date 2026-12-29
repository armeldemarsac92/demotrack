using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// La fiche d'un organisme.
internal static class OrganizationReads
{
    private const string Live = Database.Live;
    internal const int PageSize = 100;

    // Une ligne vue il y a moins d'un mois est encore d'actualité.
    private const string Recent = "(SELECT (started_at AT TIME ZONE 'Europe/Paris')::date - 31 FROM core.build WHERE state = 'publié')";

    // Presque toutes les mentions n'ont qu'un nom : les ouvrir ne dirait rien d'un numéro.
    private const string Numbered = "m.identifiers <> '[]'";

    internal const string Registrations = $"""
        SELECT DISTINCT ON (m.identifiers->0->>'value') m.id, m.identifiers->0->>'value' AS number,
            (m.attributes->>'{Associations.Created}')::date AS created, (m.attributes->>'{Organizations.Closed}')::date AS closed
        FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
        """;
    // Une dissolution ajoute une ligne à l'historique : la dernière édition dit l'état du numéro.
    private const string LatestEdition = "ORDER BY m.identifiers->0->>'value', m.last_seen DESC, m.first_seen DESC, m.id";

    private sealed record OrgRow(string Name, string? Kind, string? Sector, string? SectorLevel, string? SectorReason, Guid? SectorProof,
        string? Siren, bool Identified, bool Overridden, bool Deduced, long Total, Array? Names);

    // Les personnes en fonction d'abord, une présidence avant les membres : l'intitulé le plus rare, puis le plus court, passe devant. Puis les plus récentes.
    internal static async Task<OrganizationShown?> ReadAsync(NpgsqlConnection db, Guid asked, int page, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var org = await db.QuerySingleAsync<OrgRow>(new CommandDefinition($"""
            SELECT name, kind, sector, sector_level AS SectorLevel, sector_reason AS SectorReason, sector_proof AS SectorProof,
                siren, identified, overridden,
                NOT EXISTS (SELECT FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
                    WHERE k.org_id = @id AND k.label <> '' AND {Numbered} AND jsonb_path_exists(m.identifiers, '$[*] ? (@.authority == "siren" || @.authority == "insee:COMM")')
                        AND NOT m.attributes ? '{Organizations.Asked}') AS deduced,
                (SELECT count(*) FROM {Live}.episode WHERE org_id = @id) AS total,
                (SELECT array_agg(DISTINCT label) FROM {Live}.org_member WHERE org_id = @id AND label <> '') AS names
            FROM {Live}.org WHERE id = @id
            """, new { id }, cancellationToken: token));
        // Un lien lu dans plusieurs pièces en a une par période : la fiche montre la dernière.
        static string Last(string edge) => $"""
            NOT EXISTS (SELECT FROM {Live}.edge n WHERE n.from_id = {edge}.from_id AND n.to_id = {edge}.to_id AND n.kind = {edge}.kind
                AND (n.last_seen, n.claim_id) > ({edge}.last_seen, {edge}.claim_id))
            """;
        // Le ministère des anciennes éditions ne sert que si aucun rattachement plus fin n'est connu.
        var links = (await db.QueryAsync<(bool Parent, Guid Id, string Name, DateOnly SeenOn, bool Current, Array Proofs)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, e.last_seen, e.last_seen >= {Recent}, ARRAY[e.claim_id]
            FROM {Live}.edge e JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE (e.kind IN ('rattachement', 'classement')
                    OR e.kind = 'ministère' AND NOT EXISTS (SELECT FROM {Live}.edge d WHERE d.from_id = e.from_id AND d.kind IN ('rattachement', 'classement')))
                AND e.kind IN ('rattachement', 'classement', 'ministère') AND (e.from_id = @id OR e.to_id = @id) AND {Last("e")}
            -- Un programme budgétaire ou une catégorie n'est pas une tutelle : le ministère qui les porte l'est.
            UNION SELECT true, o.id, o.name, least(e.last_seen, f.last_seen), least(e.last_seen, f.last_seen) >= {Recent}, ARRAY[e.claim_id, f.claim_id]
            FROM {Live}.edge e JOIN {Live}.org p ON p.id = e.to_id AND p.kind IN ('{Operateurs.Kind}', '{Operateurs.Category.Replace("'", "''")}')
                JOIN {Live}.edge f ON f.from_id = p.id AND f.kind = 'rattachement' JOIN {Live}.org o ON o.id = f.to_id
            WHERE e.from_id = @id AND e.kind = 'rattachement' AND {Last("e")} AND {Last("f")} ORDER BY 3, 2
            """, new { id }, cancellationToken: token))).ToArray();
        var successions = (await db.QueryAsync<(bool Newer, Guid Id, string Name, DateOnly On, Guid Proof)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, e.starts_on, e.claim_id
            FROM {Live}.edge e JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = 'succession' AND @id IN (e.from_id, e.to_id) ORDER BY e.starts_on DESC, o.name, o.id
            """, new { id }, cancellationToken: token))).ToArray();
        var authorities = (await db.QueryAsync<(bool Under, Guid Id, string Name, DateOnly On, string Act, Guid Proof)>(new CommandDefinition($"""
            SELECT e.from_id = @id, o.id, o.name, (c.attributes->>'publié_le')::date, c.attributes->>'acte', e.claim_id
            FROM {Live}.edge e JOIN core.claim c ON c.id = e.claim_id
                JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = '{JorfPowers.Kind}' AND @id IN (e.from_id, e.to_id) ORDER BY 4 DESC, o.name, o.id, e.claim_id
            """, new { id }, cancellationToken: token))).ToArray();
        var moves = (await db.QueryAsync<(string Kind, bool Newer, Guid Id, string Name, DateOnly On, bool Effective, string Act, Guid Proof, Guid? Effect, string? Phrase)>(new CommandDefinition($"""
            SELECT e.kind, e.from_id = @id, o.id, o.name, coalesce(v.day, e.starts_on), v.day IS NOT NULL OR c.attributes->>'{JorfMoves.Written}' = 'oui', c.attributes->>'acte', e.claim_id,
                v.id, CASE WHEN v.day IS NULL THEN v.phrase END
            FROM {Live}.edge e JOIN core.claim c ON c.id = e.claim_id
                JOIN {Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
                -- Un autre article du même texte dit quand il prend effet. Deux réponses différentes ne donnent pas de date : la première phrase est montrée.
                LEFT JOIN LATERAL (SELECT CASE WHEN count(DISTINCT coalesce(a.starts_on::text, a.details->>'{JorfMoves.Phrase}')) = 1 THEN min(a.starts_on) END AS day,
                        (array_agg(a.id ORDER BY a.record_key, a.id))[1] AS id, (array_agg(a.details->>'{JorfMoves.Phrase}' ORDER BY a.record_key, a.id))[1] AS phrase FROM core.activity a
                    WHERE a.kind = '{JorfMoves.Effect}' AND a.details->>'{JorfMoves.EffectOf}' = c.attributes->>'texte' AND a.{Ballots.Published}) v ON c.attributes->>'{JorfMoves.Written}' = 'non'
            WHERE e.kind = ANY (@kinds) AND (e.from_id = @id OR e.to_id = @id AND e.kind = '{JorfMoves.Replacement}')
            ORDER BY 5 DESC, e.kind, o.name, e.claim_id
            """, new { id, kinds = JorfMoves.Kinds }, cancellationToken: token))).ToArray();
        // Les organismes que les pièces d'un lien ne désignent que par leur nom le rendent probable.
        var doubts = await Doubts.ReadAsync(db, links.SelectMany(l => (Guid[])l.Proofs).Concat(authorities.Select(a => a.Proof)).Concat(moves.Select(m => m.Proof)),
            links.Select(l => l.Id).Concat(authorities.Select(a => a.Id)).Concat(moves.Select(m => m.Id)).Append(id), token);
        // Le répertoire des associations, quand un seul numéro est rattaché.
        var associations = (await db.QueryAsync<Registered>(new CommandDefinition(
            $"{Registrations} WHERE k.org_id = @id AND k.source = 'associations' {LatestEdition} LIMIT 2", new { id }, cancellationToken: token))).ToArray();
        var association = associations is [var one] ? one : null;
        var renamings = await db.QueryAsync<FormerName>(new CommandDefinition($"""
            SELECT claim_id AS id, label AS name, starts_on AS "from", ends_on AS until FROM {Live}.edge WHERE kind = '{Claim.Renaming}' AND from_id = @id ORDER BY ends_on DESC, id
            """, new { id }, cancellationToken: token));
        // Un service de l'annuaire : la première et la dernière édition où il figure.
        var listed = await db.QuerySingleAsync<(DateOnly? From, DateOnly? To, bool Current, Guid? First, Guid? Last)>(new CommandDefinition($"""
            SELECT min(m.first_seen), max(m.last_seen), coalesce(max(m.last_seen) >= {Recent}, false),
                (array_agg(m.id ORDER BY m.first_seen, m.last_seen DESC, m.id))[1], (array_agg(m.id ORDER BY m.last_seen DESC, m.first_seen, m.id))[1]
            FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
            WHERE k.org_id = @id AND {Numbered} AND jsonb_path_exists(m.identifiers, '$[*] ? (@.authority == "dila")')
            """, new { id }, cancellationToken: token));
        var listedNames = listed.First is null ? [] : await ListedNamesAsync(db, id, token);
        var sirenProof = org.Siren is null ? null : await db.ExecuteScalarAsync<Guid?>(new CommandDefinition($"""
            SELECT m.id FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
            WHERE k.org_id = @id AND k.label <> '' AND {Numbered} AND m.identifiers @> jsonb_build_array(jsonb_build_object('authority', 'siren', 'value', @Siren::text))
            ORDER BY m.last_seen DESC, m.id LIMIT 1
            """, new { id, org.Siren }, cancellationToken: token));
        var same = org.Siren is null ? [] : await db.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            $"SELECT id, name FROM {Live}.org WHERE siren = @Siren AND id <> @id ORDER BY name, id LIMIT {PageSize}", new { org.Siren, id }, cancellationToken: token));
        return new(id, org.Name, org.Kind, org.Sector, org.SectorLevel, org.SectorReason, org.SectorProof,
            org.Siren, org.Siren is null ? null : org.Deduced ? "probable" : "établi", sirenProof, [.. same.Select(s => new Reference(s.Id, s.Name))],
            org.Identified, org.Overridden, (string[]?)org.Names ?? [], Links(true), Links(false), Former(true), Former(false), association, [.. renamings],
            Successors(true), Successors(false), Powers(true), Powers(false),
            [.. moves.Select(m => new MoveShown(m.Kind, m.Newer, m.Id == id ? null : new(m.Id, m.Name), m.On, m.Effective, m.Phrase, m.Act, [.. new[] { m.Proof, m.Effect }.OfType<Guid>()], [.. doubts[m.Proof]]))],
            listed is ({ } from, { } to, var current, { } first, { } last) ? new(from, to, current, [.. new[] { first, last }.Distinct()]) : null, listedNames, org.Total,
            await Reads.EpisodesAsync(db, $"""
                WHERE e.org_id = @id ORDER BY s.state NOT IN ('en cours', 'à venir'),
                    CASE WHEN s.state IN ('en cours', 'à venir') THEN count(*) OVER (PARTITION BY s.state IN ('en cours', 'à venir'), lower(e.title)) END,
                    CASE WHEN s.state IN ('en cours', 'à venir') THEN length(e.title) END, coalesce(e.starts_on, e.last_seen) DESC, p.family_name, e.id
                LIMIT {PageSize} OFFSET @skip
                """, new { id, skip = (long)(page - 1) * PageSize }, token));

        Authority[] Powers(bool under) => [.. authorities.Where(a => a.Under == under).GroupBy(a => (a.Id, a.Name))
            .Select(a => new Authority(a.Key.Id, a.Key.Name, [.. a.Select(x => new Succession(x.Id, x.Act, [x.Proof], x.On))], Why(a.Select(x => new[] { x.Proof }))))];
        // Une seule façon certaine d'établir le lien suffit.
        Doubt[] Why(IEnumerable<Guid[]> ways) =>
            ways.Select(proofs => proofs.SelectMany(p => doubts[p]).DistinctBy(d => d.Id).ToArray()).MinBy(d => d.Length)!;
        Succession[] Successors(bool newer) => [.. successions.Where(s => s.Newer == newer).GroupBy(s => (s.Id, s.Name, s.On))
            .Select(s => new Succession(s.Key.Id, s.Key.Name, [.. s.Select(x => x.Proof).Distinct()], s.Key.On))];
        LinkShown[] Links(bool parent) => [.. links.Where(l => l.Parent == parent && l.Current).GroupBy(l => (l.Id, l.Name))
            .Select(l => new LinkShown(l.Key.Id, l.Key.Name, [.. l.SelectMany(x => (Guid[])x.Proofs).Distinct()], Why(l.Select(x => (Guid[])x.Proofs))))];
        FormerLink[] Former(bool parent) => [.. links.Where(l => l.Parent == parent && !l.Current).GroupBy(l => (l.Id, l.Name))
            .Where(l => !links.Any(x => x.Parent == parent && x.Current && x.Id == l.Key.Id))
            .Select(l => new FormerLink(l.Key.Id, l.Key.Name, [.. l.SelectMany(x => (Guid[])x.Proofs).Distinct()], l.Max(x => x.SeenOn),
                Why(l.Select(x => (Guid[])x.Proofs)))).OrderByDescending(l => l.SeenOn)];
    }

    // L'annuaire garde le numéro d'un service qui change de nom. Chaque nom, du premier au dernier, avec les dates où il y figure. Vide quand il n'en a eu qu'un.
    private static async Task<ListedName[]> ListedNamesAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var numbers = (await db.QueryAsync<string>(new CommandDefinition($"""
            SELECT DISTINCT jsonb_build_array(i)::text FROM {Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id, jsonb_array_elements(m.identifiers) i
            WHERE k.org_id = @id AND k.source = 'dila' AND i->>'authority' = 'dila'
            """, new { id }, cancellationToken: token))).ToArray();
        var rows = await db.QueryAsync<(Guid Id, string Name, Guid OrgId, string Org, DateOnly From, DateOnly To)>(new CommandDefinition($"""
            SELECT m.id, m.label, o.id, o.name, m.first_seen, m.last_seen
            FROM core.org_mention m JOIN {Live}.org_member k ON k.mention_id = m.id JOIN {Live}.org o ON o.id = k.org_id
            WHERE m.source = 'dila' AND m.label <> '' AND m.identifiers @> ANY (@numbers::jsonb[]) ORDER BY m.first_seen, m.last_seen, m.id
            """, new { numbers }, cancellationToken: token));
        // Deux éditions de suite au même nom ne font qu'une période. Un nom repris plus tard en ouvre une autre.
        var names = new List<ListedName>();
        foreach (var row in rows)
        {
            Reference? other = row.OrgId == id ? null : new(row.OrgId, row.Org);
            var same = names.Count > 0 && names[^1].Organization == other && Names.Label(names[^1].Name) == Names.Label(row.Name) ? names[^1] : null;
            if (same is not null)
                names.RemoveAt(names.Count - 1);
            names.Add(new(same is null ? [row.Id] : [same.Proofs[0], row.Id], row.Name, other, same?.From ?? row.From, row.To));
        }
        return names.Count > 1 ? [.. names] : [];
    }
}
