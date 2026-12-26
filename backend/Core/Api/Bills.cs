using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Law : le numéro de la loi promulguée.
internal sealed record BillListed(string Key, string Title, string? Procedure, DateShown? Filed, DateShown? Enacted, string? Law, string? LawTitle);
internal sealed record BillsShown(long Total, BillListed[] Items, FileRead[] Files);
// Person est vide quand aucune fiche ne porte l'identifiant.
internal sealed record Carrier(string Official, Reference? Person, string Role);
internal sealed record ActShown(Guid Id, string Key, string Stage, string? Chamber, string Title, DateShown? Date, string? Outcome, string? Body, string? Url, Carrier[] Carriers);
internal sealed record BallotListed(string Key, string Number, string Title, DateShown? Date, string? Outcome, string Source);
internal sealed record AmendmentCount(string Source, string? Status, long Count);
internal sealed record BillShown(BillListed Bill, string Url, string? LawUrl, Carrier[] Sponsors, ActShown[] Steps, BallotListed[] Ballots, AmendmentCount[] Amendments, string Locator, FileRead[] Files);

// Un texte de loi, de son dépôt à sa promulgation : étapes, rapporteurs, scrutins et amendements des deux chambres.
internal static class Bills
{
    private sealed record Row(Guid Id, string Key, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision,
        string? Procedure, string? Law, string? LawTitle, string Url, string? LawUrl, string? Senate, string Locator, Guid DocumentId, long Total);
    private sealed record StepRow(Guid Id, string Key, string Stage, string? Chamber, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string? Body, string? Url, string? Texts, string? Ballots);
    private sealed record BallotRow(string Key, string Number, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string Source, Guid DocumentId);

    private const string Columns = """
        a.id, a.record_key AS key, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.ends_raw AS endsRaw, a.ends_on AS endsOn, a.ends_precision AS endsPrecision,
        a.details->>'procédure' AS procedure, a.details->>'loi' AS law, a.details->>'titre_loi' AS lawTitle, a.details->>'page' AS url, a.details->>'page_loi' AS lawUrl, a.details->>'sénat' AS senate, a.locator, a.document_id AS documentId
        """;

    // Les textes les plus récents, promulgués d'abord. Un fichier plus récent remplace le dossier : until_build le dit.
    internal static async Task<BillsShown> ListAsync(NpgsqlConnection db, Wanted wanted, int page, int size, CancellationToken token)
    {
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT {Columns}, count(*) OVER () AS total FROM core.activity a WHERE a.kind = '{DossiersLegislatifs.Kind}' AND a.{Ballots.Published}
                AND {Wanted.Matches("concat_ws(' ', a.title, a.details->>'loi', a.details->>'titre_loi')", "coalesce(a.ends_on, a.starts_on)")}
            ORDER BY a.ends_on DESC NULLS LAST, a.starts_on DESC NULLS LAST, a.record_key LIMIT @size OFFSET @skip
            """, new { words = wanted.Words, from = wanted.From, to = wanted.To, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        return new(rows.FirstOrDefault()?.Total ?? 0, [.. rows.Select(Listed)], await Amendments.FilesAsync(db, rows.Select(r => r.DocumentId).Distinct().ToArray(), token));
    }

    internal static async Task<BillShown?> ReadAsync(NpgsqlConnection db, string key, CancellationToken token)
    {
        if (await db.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"""
            SELECT {Columns}, 1::bigint AS total FROM core.activity a WHERE a.source = '{DossiersLegislatifs.Id}' AND a.record_key = @key AND a.kind = '{DossiersLegislatifs.Kind}' AND a.{Ballots.Published} LIMIT 1
            """, new { key }, cancellationToken: token)) is not { } bill)
            return null;
        var steps = (await db.QueryAsync<StepRow>(new CommandDefinition($"""
            SELECT a.id, a.record_key AS key, a.details->>'stade' AS stage, a.details->>'chambre' AS chamber, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.status, o.label AS body,
                a.details->>'page' AS url, a.details->>'textes' AS texts, a.details->>'scrutins' AS ballots
            FROM core.activity a LEFT JOIN LATERAL (SELECT label FROM core.org_mention WHERE source = 'assemblee' AND record_key = a.details->>'organe' ORDER BY last_seen DESC, id LIMIT 1) o ON true
            WHERE a.parent_id = @Id AND a.kind = '{DossiersLegislatifs.Step}' AND a.{Ballots.Published} ORDER BY (a.details->>'rang')::int
            """, new { bill.Id }, cancellationToken: token))).ToArray();
        var carriers = (await db.QueryAsync<(Guid Activity, string Official, Guid? Id, string? Name, string Role)>(new CommandDefinition($"""
            SELECT t.activity_id, m.record_key, p.id, p.name, t.value FROM core.participation t JOIN core.person_mention m ON m.id = t.person_id
                LEFT JOIN {Database.Live}.person_member k ON k.mention_id = t.person_id LEFT JOIN {Database.Live}.person p ON p.id = k.person_id
            WHERE t.activity_id = ANY (@ids) AND t.{Ballots.Published} ORDER BY p.family_name, p.given_names, m.record_key
            """, new { ids = steps.Select(s => s.Id).Append(bill.Id).ToArray() }, cancellationToken: token)))
            .ToLookup(c => c.Activity, c => new Carrier(c.Official, c.Id is { } id ? new(id, c.Name!) : null, c.Role));
        // Le scrutin nomme son dossier, ou l'étape nomme son scrutin.
        var ballots = (await db.QueryAsync<BallotRow>(new CommandDefinition($"""
            SELECT a.record_key AS key, a.details->>'numéro' AS number, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.status, a.source, a.document_id AS documentId
            FROM core.activity a WHERE a.kind = '{ScrutinsAssemblee.Kind}' AND a.{Ballots.Published}
                AND a.id IN (SELECT id FROM core.activity WHERE details->>'{DossiersLegislatifs.Key}' = ANY (@folders) UNION SELECT id FROM core.activity WHERE source = 'assemblee-scrutins' AND record_key = ANY (@named))
            ORDER BY a.starts_on DESC, length(a.record_key) DESC, a.record_key DESC
            """, new { folders = new[] { bill.Key, bill.Senate }.OfType<string>().ToArray(), named = Cited(s => s.Ballots) }, cancellationToken: token))).ToArray();
        var amendments = (await db.QueryAsync<(string Source, string? Status, long Count, Guid[] Documents)>(new CommandDefinition($"""
            SELECT a.source, a.status, count(*), array_agg(DISTINCT a.document_id) FROM core.activity a WHERE a.kind = '{AmendementsAssemblee.Kind}' AND a.{Ballots.Published} AND a.details->>'{AmendementsAssemblee.BillKey}' = ANY (
                SELECT unnest(@texts) UNION SELECT record_key FROM core.activity WHERE kind = '{AmendementsAssemblee.Bill}' AND details->>'page' = 'https://www.senat.fr/dossier-legislatif/' || @Senate || '.html')
            GROUP BY 1, 2 ORDER BY 1, 3 DESC, 2
            """, new { texts = Cited(s => s.Texts), bill.Senate }, cancellationToken: token))).ToArray();
        return new(Listed(bill), bill.Url, bill.LawUrl, [.. carriers[bill.Id]],
            [.. steps.Select(s => new ActShown(s.Id, s.Key, s.Stage, s.Chamber, s.Title, Date(s.StartsRaw, s.StartsOn, s.StartsPrecision), s.Status, s.Body, s.Url, [.. carriers[s.Id]]))],
            [.. ballots.Select(b => new BallotListed(b.Key, b.Number, b.Title, Date(b.StartsRaw, b.StartsOn, b.StartsPrecision), b.Status, b.Source))],
            [.. amendments.Select(a => new AmendmentCount(a.Source, a.Status, a.Count))], bill.Locator,
            await Amendments.FilesAsync(db, ballots.Select(b => b.DocumentId).Concat(amendments.SelectMany(a => a.Documents)).Append(bill.DocumentId).Distinct().ToArray(), token));

        string[] Cited(Func<StepRow, string?> list) => [.. steps.SelectMany(s => list(s)?.Split(' ') ?? []).Distinct()];
    }

    // Le dossier d'un scrutin, s'il est connu.
    internal static async Task<BillListed?> OfAsync(NpgsqlConnection db, string? folder, CancellationToken token) =>
        folder is null ? null : await db.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"""
            SELECT {Columns}, 1::bigint AS total FROM core.activity a WHERE a.source = '{DossiersLegislatifs.Id}' AND a.kind = '{DossiersLegislatifs.Kind}' AND a.{Ballots.Published}
                AND (a.record_key = @folder OR a.details->>'{DossiersLegislatifs.Senate}' = @folder) ORDER BY a.record_key LIMIT 1
            """, new { folder }, cancellationToken: token)) is { } row ? Listed(row) : null;

    private static BillListed Listed(Row row) => new(row.Key, row.Title, row.Procedure, Date(row.StartsRaw, row.StartsOn, row.StartsPrecision), Date(row.EndsRaw, row.EndsOn, row.EndsPrecision), row.Law, row.LawTitle);
    private static DateShown? Date(string? raw, DateOnly? on, string? precision) => on is { } day ? new(raw, day, precision!) : null;
}
