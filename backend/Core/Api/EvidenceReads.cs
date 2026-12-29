using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// La pièce d'un fait, d'un lien, d'une inscription ou d'une activité.
internal static class EvidenceReads
{
    private const string Live = Database.Live;

    private sealed record LinkRow(string File, string Sha256, string Source, string? Page, string License, DateOnly? EditionOn, DateOnly CheckedOn,
        string Locator, string Excerpt, string Kind, Guid FromId, string From, Guid ToId, string To,
        DateOnly? StartsOn, DateOnly? EndsOn, string? Label, string? Next);
    private sealed record ActivityRow(string File, string Sha256, string Source, string? Page, string License, DateOnly? EditionOn, DateOnly CheckedOn,
        string Locator, string Excerpt, string Kind, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision,
        Guid Id, string? Role, Guid? PersonId, string? Person);
    private sealed record ListingRow(string File, string Sha256, string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn,
        string Locator, string Excerpt, string Level, bool Namesake, Guid OrgId, string Org, string Label, string? Siren, DateOnly From, DateOnly To,
        string? FirstFile, string? FirstSha256);

    // La pièce seule, avec le fait qu'elle atteste. Vide quand elle a été retirée ou remplacée.
    internal static async Task<EvidenceShown?> ReadAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<Reads.ProofRow>(new CommandDefinition($"{Reads.Proofs} WHERE v.claim_id = @id ORDER BY v.episode_id LIMIT 1",
            new { id }, cancellationToken: token));
        if (row is not null)
            return new(row.Shown, row.File, row.Sha256, (await Reads.EpisodesAsync(db, "WHERE e.id = @episode", new { episode = row.EpisodeId }, token))[0], null);
        var link = await db.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, e.source, c.attributes->>'page' AS page, d.license, d.published_on AS editionOn,
                (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn,
                e.locator, e.excerpt, e.kind, e.from_id AS fromId, a.name AS "from", e.to_id AS toId, b.name AS "to",
                CASE WHEN c.attributes->>'{JorfMoves.Written}' IS DISTINCT FROM 'non' THEN e.starts_on END AS startsOn,
                e.ends_on AS endsOn, e.label, c.attributes->>'nom_suivant' AS next
            FROM {Live}.edge e JOIN core.document d ON d.id = e.document_id JOIN {Live}.org a ON a.id = e.from_id JOIN {Live}.org b ON b.id = e.to_id
            LEFT JOIN core.claim c ON c.id = e.claim_id WHERE e.claim_id = @id ORDER BY e.id LIMIT 1
            """, new { id }, cancellationToken: token));
        if (link is null)
            return await RegistrationAsync(db, id, token) ?? await ListingAsync(db, id, token) ?? await ActivityAsync(db, id, token);
        Doubt[] doubts = [.. (await Doubts.ReadAsync(db, [id], [link.FromId, link.ToId], token))[id]];
        // Un ancien secteur et un ancien nom relient une fiche à elle-même.
        if (link.Kind == Claim.FormerSector)
            return new(Proof(link, "ancien secteur"), link.File, link.Sha256, null, null) { FormerSector = new(new(link.FromId, link.From), link.Label!, link.EndsOn!.Value) };
        if (link.Next is { } next && link.FromId == link.ToId)
            return new(Proof(link, "ancien nom"), link.File, link.Sha256, null, null) { Renaming = new(link.Label!, next, link.EndsOn!.Value) };
        return new(Proof(link, "lien"), link.File, link.Sha256, null, new(link.Kind, new(link.FromId, link.From), new(link.ToId, link.To), link.StartsOn, doubts));

        ProofShown Proof(LinkRow row, string proves) => new(id, row.Source, row.Page ?? row.File, row.Page is not null, row.License, row.EditionOn, row.CheckedOn,
            row.Locator, row.Excerpt, [proves], doubts.Length > 0 ? "probable" : "établi");
    }

    private static async Task<EvidenceShown?> RegistrationAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, m.source, NULL::text AS page, d.license, d.published_on AS editionOn,
                (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, m.locator, m.excerpt,
                'inscription' AS kind, o.id AS fromId, o.name AS "from", o.id AS toId, o.name AS "to",
                NULL::date AS startsOn, NULL::date AS endsOn, NULL::text AS label, NULL::text AS next
            FROM {Live}.org_member k JOIN {Live}.org o ON o.id = k.org_id JOIN core.org_mention m ON m.id = k.mention_id
                JOIN core.document d ON d.id = m.document_id
            WHERE m.id = @id AND m.source = 'associations'
            """, new { id }, cancellationToken: token));
        if (row is null)
            return null;
        var proof = new ProofShown(id, row.Source, row.File, false, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, ["inscription"], "probable");
        return new(proof, row.File, row.Sha256, null, null)
        {
            Registration = new(new(row.FromId, row.From), await db.QuerySingleAsync<Registered>(new CommandDefinition(
                $"{OrganizationReads.Registrations} WHERE m.id = @id", new { id }, cancellationToken: token)))
        };
    }

    // L'inscription d'un organisme dans un référentiel : elle porte un identifiant officiel. Une simple citation n'en est pas une.
    private static async Task<EvidenceShown?> ListingAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<ListingRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, m.source, d.license, d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn,
                m.locator, m.excerpt, k.level, k.namesake, o.id AS orgId, o.name AS org, m.label,
                jsonb_path_query_first(m.identifiers, '$[*] ? (@.authority == "siren").value') #>> ARRAY[]::text[] AS siren,
                m.first_seen AS "from", m.last_seen AS "to", f.url AS firstFile, f.sha256 AS firstSha256
            FROM (SELECT mention_id, org_id, level, false AS namesake FROM {Live}.org_member WHERE mention_id = @id
                UNION ALL SELECT sector_proof, id, 'probable', true FROM {Live}.org WHERE sector_proof = @id ORDER BY namesake, org_id LIMIT 1) k
            JOIN {Live}.org o ON o.id = k.org_id JOIN core.org_mention m ON m.id = k.mention_id JOIN core.document d ON d.id = m.document_id
            LEFT JOIN LATERAL (SELECT url, sha256 FROM core.document WHERE source = m.source AND published_on = m.first_seen AND id <> d.id
                ORDER BY fetched_at DESC, id LIMIT 1) f ON m.first_seen < m.last_seen
            WHERE m.id = @id AND m.label <> '' AND m.identifiers <> '[]'
            """, new { id }, cancellationToken: token));
        if (row is null)
            return null;
        var proof = new ProofShown(id, row.Source, row.File, false, row.License, row.EditionOn, row.CheckedOn, row.Locator, row.Excerpt, ["inscription"], row.Level);
        var first = row.FirstFile is null ? null : new EditionShown(row.From, row.FirstFile, row.FirstSha256!);
        return new(proof, row.File, row.Sha256, null, null)
        {
            Listing = new(new(row.OrgId, row.Org), row.Label, row.Siren, row.From, row.To, first, row.Namesake)
        };
    }

    // Une activité, de n'importe quel type, ou la part qu'y prend une personne : le fichier qui la porte, et non le dernier de sa source.
    private static async Task<EvidenceShown?> ActivityAsync(NpgsqlConnection db, Guid id, CancellationToken token)
    {
        var row = await db.QueryFirstOrDefaultAsync<ActivityRow>(new CommandDefinition($"""
            SELECT d.url AS file, d.sha256, a.source, a.details->>'page' AS page, d.license, d.published_on AS editionOn,
                (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, coalesce(t.locator, a.locator) AS locator, a.excerpt,
                a.kind, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.id, t.role, p.id AS personId, p.name AS person
            FROM (SELECT * FROM core.activity WHERE {Ballots.Published}) a
                LEFT JOIN (SELECT * FROM core.participation WHERE id = @id AND {Ballots.Published}) t ON t.activity_id = a.id
                LEFT JOIN {Live}.person_member k ON k.mention_id = t.person_id LEFT JOIN {Live}.person p ON p.id = k.person_id
                JOIN core.document d ON d.id = coalesce(t.document_id, a.document_id)
            WHERE a.id = coalesce((SELECT activity_id FROM core.participation WHERE id = @id), @id) AND (a.id = @id OR p.id IS NOT NULL)
            """, new { id }, cancellationToken: token));
        if (row is null)
            return null;
        var proof = new ProofShown(id, row.Source, row.Page ?? row.File, row.Page is not null, row.License, row.EditionOn, row.CheckedOn,
            row.Locator, row.Excerpt, [row.Kind], "établi");
        return new(proof, row.File, row.Sha256, null, null)
        {
            Activity = new(row.Id, row.Kind, row.Title, Reads.Date(row.StartsRaw, row.StartsOn, row.StartsPrecision), Reads.Refer(row.PersonId, row.Person), row.Role)
        };
    }
}
