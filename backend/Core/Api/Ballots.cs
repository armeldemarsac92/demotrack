using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Published : le nombre annoncé par la source. Named : le nombre de votants qu'elle nomme.
internal sealed record Tally(string Position, int? Published, int Named);
// Person est vide quand aucune fiche ne porte l'identifiant du votant.
internal sealed record VoteShown(string Official, Reference? Person, string Position, string? Note);
internal sealed record BallotShown(string Key, string Number, string Title, DateShown? Date, string? Outcome, string? Type, bool EveryVoteNamed, Tally[] Tallies, VoteShown[] Votes,
    string Source, string Url, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string File, string Sha256, BillListed? Bill);

// Un scrutin, désigné par son numéro officiel, avec la position de chacun.
internal static class Ballots
{
    private sealed record Row(Guid Id, string Key, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string Details, string Source, string License,
        DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string File, string Sha256);

    // Seulement ce que le calcul en ligne connaissait.
    internal const string Published = "since_build <= (SELECT id FROM core.build WHERE state = 'publié') AND (until_build IS NULL OR until_build > (SELECT id FROM core.build WHERE state = 'publié'))";

    internal static async Task<BallotShown?> ReadAsync(NpgsqlConnection db, string key, CancellationToken token)
    {
        // Une correction du scrutin ou d'un vote ajoute une ligne : la plus récente l'emporte.
        if (await db.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"""
            SELECT a.id, a.record_key AS key, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.status, a.details::text AS details, a.source, d.license,
                d.published_on AS editionOn, (d.checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, a.locator, d.url AS file, d.sha256
            FROM core.activity a JOIN core.document d ON d.id = a.document_id WHERE a.kind = '{ScrutinsAssemblee.Kind}' AND a.record_key = @key AND a.{Published} ORDER BY a.last_seen DESC, a.id LIMIT 1
            """, new { key }, cancellationToken: token)) is not { } ballot)
            return null;
        var details = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(ballot.Details)!;
        var votes = (await db.QueryAsync<(string Official, Guid? Id, string? Name, string Value)>(new CommandDefinition($"""
            SELECT official, id, name, value FROM (
                SELECT DISTINCT ON (t.record_key) m.record_key AS official, p.id, p.name, p.family_name, p.given_names, t.value FROM core.participation t JOIN core.person_mention m ON m.id = t.person_id
                    LEFT JOIN {Database.Live}.person_member k ON k.mention_id = t.person_id LEFT JOIN {Database.Live}.person p ON p.id = k.person_id
                WHERE t.activity_id = @Id AND t.role = '{ScrutinsAssemblee.Voter}' AND t.{Published} ORDER BY t.record_key, t.last_seen DESC, t.id) v
            ORDER BY family_name, given_names, official
            """, new { ballot.Id }, cancellationToken: token)))
            .Select(v => (v, Parts: v.Value.Split(", ", 2))).Select(x => new VoteShown(x.v.Official, x.v.Id is { } id ? new(id, x.v.Name!) : null, x.Parts[0], x.Parts.ElementAtOrDefault(1))).ToArray();
        return new(ballot.Key, details["numéro"], ballot.Title, ballot.StartsOn is { } on ? new(ballot.StartsRaw, on, ballot.StartsPrecision!) : null, ballot.Status, details.GetValueOrDefault("type"),
            details.GetValueOrDefault("publication") == ScrutinsAssemblee.EveryName,
            [.. ScrutinsAssemblee.Positions.Select(p => new Tally(p.Position, int.TryParse(details.GetValueOrDefault(p.Position), out var published) ? published : null, votes.Count(v => v.Position == p.Position)))],
            votes, ballot.Source, details["page"], ballot.License, ballot.EditionOn, ballot.CheckedOn, ballot.Locator, ballot.File, ballot.Sha256, await Bills.OfAsync(db, details.GetValueOrDefault(DossiersLegislatifs.Key), token));
    }
}
