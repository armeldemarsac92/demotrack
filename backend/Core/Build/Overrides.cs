using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Les fusions décidées à la main. Elles passent avant tout score.
internal sealed record Overrides(IReadOnlyList<(Guid First, Guid Second)> Joined, IReadOnlyList<(Guid First, Guid Second)> Separated)
{
    internal static async Task<Overrides> LoadAsync(NpgsqlConnection db, CancellationToken token)
    {
        var rows = (await db.QueryAsync<(Guid First, Guid Second, string Decision)>(new CommandDefinition(
            "SELECT first_mention, second_mention, decision FROM core.override ORDER BY 1, 2", cancellationToken: token))).ToArray();
        return new([.. rows.Where(r => r.Decision == "réunir").Select(r => (r.First, r.Second))],
            [.. rows.Where(r => r.Decision == "séparer").Select(r => (r.First, r.Second))]);
    }

    // La dernière décision prise sur une paire remplace la précédente.
    internal static async Task SaveAsync(NpgsqlDataSource database, string decision, Guid first, Guid second, string author, string reason,
        DateTimeOffset now, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var kinds = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT 'personne' FROM core.person_mention WHERE id IN (@first, @second)
            UNION ALL SELECT 'organisme' FROM core.org_mention WHERE id IN (@first, @second)
            """, new { first, second }, cancellationToken: token))).ToArray();
        if (first == second || kinds.Length != 2 || kinds[0] != kinds[1])
            throw new InvalidOperationException("Donner deux mentions différentes et connues, de deux personnes ou de deux organismes.");
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO core.override (first_mention, second_mention, decision, author, reason, decided_at)
            VALUES (least(@first, @second), greatest(@first, @second), @decision, @author, @reason, @now)
            ON CONFLICT (first_mention, second_mention) DO UPDATE SET
                decision = excluded.decision, author = excluded.author, reason = excluded.reason, decided_at = excluded.decided_at
            """, new { first, second, decision, author, reason, now }, cancellationToken: token));
    }

    internal HashSet<Guid> Touched() => [.. Joined.Concat(Separated).SelectMany(pair => new[] { pair.First, pair.Second })];
}
