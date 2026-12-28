using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// La fiche d'une personne.
internal static class PersonReads
{
    private const string Live = Database.Live;

    private sealed record RecusalRow(Guid Id, string Title, string Office, string Text, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision,
        string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision, string? Ended, Guid? Repeal, string Url, string? Missing);
    private sealed record PersonRow(string Name, string GivenNames, string FamilyName, string? UsageName, string Level, bool Overridden);

    internal static async Task<PersonShown?> ReadAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var person = await db.QuerySingleAsync<PersonRow>(new CommandDefinition($"""
            SELECT name, given_names AS givenNames, family_name AS familyName, usage_name AS usageName, level, overridden FROM {Live}.person WHERE id = @id
            """, new { id }, cancellationToken: token));
        var matches = await db.QueryAsync<(string, string, string, string[])>(new CommandDefinition($"""
            SELECT DISTINCT m.source, p.raw_name, m.level, m.reasons FROM {Live}.person_member m JOIN core.person_mention p ON p.id = m.mention_id
            WHERE m.person_id = @id AND cardinality(m.reasons) > 0 ORDER BY m.level DESC, 1, 2, 4
            """, new { id }, cancellationToken: token));
        var homonyms = (await db.QueryAsync<Reference>(new CommandDefinition($"""
            SELECT p.id, p.name FROM {Live}.edge e JOIN {Live}.person p ON p.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = 'homonyme possible' AND (e.from_id = @id OR e.to_id = @id) ORDER BY e.score DESC, p.id
            """, new { id }, cancellationToken: token))).ToArray();
        var latest = await Reads.LatestAsync(db, [.. homonyms.Select(h => h.Id)], token);
        var (votes, amendments, questions, speeches, works, presences, colleagues) = await db.QuerySingleAsync<(bool, bool, bool, bool, bool, bool, bool)>(new CommandDefinition($"""
            SELECT {Any(ScrutinsAssemblee.Voter)}, {Any(AmendementsAssemblee.Author, AmendementsAssemblee.Cosigner)}, {Any(QuestionsAssemblee.Asker)}, {Any(Speeches.Speaker)}, {Any(EuropeanWorks.Roles)},
                {Any(Participation.Present, Participation.Excused, Participation.Absent)}, {Colleagues.Any}
            """, new { id }, cancellationToken: token));
        var recusals = (await db.QueryAsync<RecusalRow>(new CommandDefinition($"""
                SELECT a.id, a.title, t.value AS office, a.excerpt AS text, a.starts_raw AS startsRaw, a.starts_on AS startsOn,
                    a.starts_precision AS startsPrecision, a.ends_raw AS endsRaw, a.ends_on AS endsOn, a.ends_precision AS endsPrecision,
                    a.details->>'fin' AS ended,
                    (SELECT f.id FROM core.activity f WHERE f.source = a.source AND f.record_key = a.details->>'abrogé_par' AND f.{Ballots.Published}
                        ORDER BY f.last_seen DESC, f.id LIMIT 1) AS repeal,
                    a.details->>'page' AS url, a.details->>'sans_article' AS missing
                FROM ({Votes.Taken($"'{Deports.Minister}'")}) t JOIN core.activity a ON a.id = t.activity_id ORDER BY a.starts_on DESC, a.record_key DESC
                """, new { id }, cancellationToken: token))).ToArray();
        var doubts = await Doubts.ReadAsync(db, recusals.Select(r => r.Id), [id], token);
        return new(id, person.Name, person.GivenNames, person.FamilyName, person.UsageName, person.Level, person.Overridden,
            [.. matches.Select(m => new MatchShown(m.Item1, m.Item2, m.Item3, m.Item4))],
            [.. homonyms.Select(h => new HomonymShown(h.Id, h.Name, latest.GetValueOrDefault(h.Id)))], votes, amendments, questions, speeches, works, presences, colleagues,
            [.. recusals.Select(r => new RecusalShown(r.Id, r.Title, r.Office, r.Text, Reads.Date(r.StartsRaw, r.StartsOn, r.StartsPrecision),
                Reads.Date(r.EndsRaw, r.EndsOn, r.EndsPrecision), r.Ended, r.Repeal, r.Url, r.Missing, [.. doubts[r.Id]]))],
            Declared.Settle(await Reads.EpisodesAsync(db, "WHERE e.person_id = @id ORDER BY coalesce(e.starts_on, e.last_seen) DESC, e.title, e.id", new { id }, token)));

        static string Any(params string[] roles) => $"""
            EXISTS (SELECT FROM core.participation t WHERE t.person_id = ANY (ARRAY(SELECT mention_id FROM {Live}.person_member WHERE person_id = @id))
                AND t.role IN ('{string.Join("', '", roles)}') AND t.{Ballots.Published})
            """;
    }
}
