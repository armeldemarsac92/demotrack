using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Published : le nombre annoncé par la source. Named : le nombre de votants qu'elle nomme, montrés ici ou non.
internal sealed record Tally(string Position, int? Published, int Named);
// Person est vide quand aucune fiche ne porte l'identifiant du votant.
// Group : le groupe politique de l'élu le jour du scrutin.
internal sealed record VoteShown(string Official, Reference? Person, string Position, string? Note, GroupShown? Group);
internal sealed record BallotShown(string Key, string Number, string Title, DateShown? Date, string? Outcome, string? Type, bool EveryVoteNamed, bool OnlyFrench, Tally[] Tallies, VoteShown[] Votes,
    string Source, string Url, string License, DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string File, string Sha256, BillListed? Bill);

// Un scrutin, désigné par son numéro officiel, avec la position de chacun.
internal static class Ballots
{
    private sealed record Row(Guid Id, string Key, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string Details, string Source, string License,
        DateOnly? EditionOn, DateOnly CheckedOn, string Locator, string File, string Sha256);

    // Seulement ce que le calcul en ligne connaissait.
    internal const string Published = "since_build <= (SELECT id FROM core.build WHERE state = 'publié') AND (until_build IS NULL OR until_build > (SELECT id FROM core.build WHERE state = 'publié'))";

    // Proof : la pièce qui atteste l'appartenance, d'abord celle qui donne sa date de début.
    // Le groupe d'une personne à une date, sous le nom « g ». Une appartenance sans date de début n'en dit rien. Le jour d'un changement, le nouveau groupe l'emporte.
    internal static string GroupOn(string person, string day) => $"""
        LEFT JOIN LATERAL (SELECT o.id, o.name, (SELECT v.claim_id FROM {Database.Live}.episode_evidence v WHERE v.episode_id = e.id ORDER BY 'début' = ANY (v.proves) DESC, v.claim_id LIMIT 1) AS proof FROM {Database.Live}.episode e JOIN {Database.Live}.org o ON o.id = e.org_id
            WHERE e.person_id = {person} AND e.kind = 'fonction parlementaire' AND e.starts_on <= {day} AND (e.ends_on IS NULL OR e.ends_on >= {day})
                AND EXISTS (SELECT FROM {Database.Live}.org_member k JOIN core.org_mention m ON m.id = k.mention_id WHERE k.org_id = o.id AND m.attributes->>'type' IN ('{Assemblee.Group}', '{ParlementEuropeen.Group}'))
            ORDER BY e.starts_on DESC, e.id LIMIT 1) g ON true
        """;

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
        var votes = (await db.QueryAsync<(string Official, Guid? Id, string? Name, string Value, Guid? GroupId, string? Group, Guid? Proof)>(new CommandDefinition($"""
            SELECT official, v.id, v.name, value, g.id, g.name, g.proof FROM (
                SELECT DISTINCT ON (t.record_key) m.record_key AS official, p.id, p.name, p.family_name, p.given_names, t.value FROM core.participation t JOIN core.person_mention m ON m.id = t.person_id
                    LEFT JOIN {Database.Live}.person_member k ON k.mention_id = t.person_id LEFT JOIN {Database.Live}.person p ON p.id = k.person_id
                WHERE t.activity_id = @Id AND t.role = '{ScrutinsAssemblee.Voter}' AND t.{Published} ORDER BY t.record_key, t.last_seen DESC, t.id) v
                {GroupOn("v.id", "@StartsOn::date")}
            ORDER BY family_name, given_names, official
            """, new { ballot.Id, StartsOn = ballot.StartsOn?.ToString("yyyy-MM-dd") }, cancellationToken: token)))
            .Select(v => (v, Parts: v.Value.Split(", ", 2))).Select(x => new VoteShown(x.v.Official, x.v.Id is { } id ? new(id, x.v.Name!) : null, x.Parts[0], x.Parts.ElementAtOrDefault(1), x.v.GroupId is { } group ? new(group, x.v.Group!, x.v.Proof!.Value) : null)).ToArray();
        return new(ballot.Key, details["numéro"], ballot.Title, ballot.StartsOn is { } on ? new(ballot.StartsRaw, on, ballot.StartsPrecision!) : null, ballot.Status, details.GetValueOrDefault("type"),
            details.GetValueOrDefault("publication") is ScrutinsAssemblee.EveryName or VotesEuropeens.French, details.GetValueOrDefault("publication") == VotesEuropeens.French,
            [.. ScrutinsAssemblee.Positions.Select(p => new Tally(p.Position, int.TryParse(details.GetValueOrDefault(p.Position), out var published) ? published : null,
                int.TryParse(details.GetValueOrDefault(VotesEuropeens.Counted + p.Position), out var counted) ? counted : votes.Count(v => v.Position == p.Position)))],
            votes, ballot.Source, details["page"], ballot.License, ballot.EditionOn, ballot.CheckedOn, ballot.Locator, ballot.File, ballot.Sha256, await Bills.OfAsync(db, details.GetValueOrDefault(DossiersLegislatifs.Key), token));
    }
}
