using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

internal sealed class BuildInProgressException() : Exception("Un calcul est déjà en cours. Attendre sa fin avant d'en lancer un autre.");

// Recalcule tout dans un schéma neuf, puis le met en ligne d'un bloc. En cas d'échec, la version en ligne ne change pas.
internal sealed class Builder(NpgsqlDataSource database, TimeProvider clock)
{
    private const string Next = "next";
    private const string Previous = "previous";
    private const long Lock = 7_310_347;

    // Appelé au début de chaque étape.
    internal Action<string> Step { get; init; } = _ => { };

    internal async Task<long> RunAsync(CancellationToken token)
    {
        await using var db = await LockAsync(token);
        var id = await db.ExecuteScalarAsync<long>(new CommandDefinition("""
            UPDATE core.build SET state = 'échoué', message = 'Calcul interrompu.' WHERE state = 'en cours';
            INSERT INTO core.build (started_at, state) VALUES (@now, 'en cours') RETURNING id
            """, new { now = clock.GetUtcNow() }, cancellationToken: token));
        try
        {
            await ComputeAsync(db, token);
            Step("publier");
            await using var transaction = await db.BeginTransactionAsync(token);
            await db.ExecuteAsync(new CommandDefinition($"""
                DROP SCHEMA IF EXISTS {Previous} CASCADE;
                ALTER SCHEMA {Database.Live} RENAME TO {Previous};
                ALTER SCHEMA {Next} RENAME TO {Database.Live};
                UPDATE core.build SET state = 'remplacé' WHERE state = 'publié';
                UPDATE core.build SET state = 'publié', finished_at = @now WHERE id = @id;
                """, new { id, now = clock.GetUtcNow() }, transaction, cancellationToken: token));
            await transaction.CommitAsync(token);
            return id;
        }
        catch (Exception failure)
        {
            // La connexion peut être perdue ou annulée : noter l'échec sur une autre.
            await using var other = await database.OpenConnectionAsync(CancellationToken.None);
            await other.ExecuteAsync("UPDATE core.build SET state = 'échoué', finished_at = @now, message = @message WHERE id = @id",
                new { id, now = clock.GetUtcNow(), message = failure.Message });
            throw;
        }
    }

    // Remet en ligne la version précédente. Une seconde fois, revient à la plus récente.
    internal async Task RestoreAsync(CancellationToken token)
    {
        await using var db = await LockAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT to_regnamespace(@Previous) IS NOT NULL",
            new { Previous }, transaction, cancellationToken: token)))
            throw new InvalidOperationException("Aucune version précédente à remettre en ligne.");
        await db.ExecuteAsync(new CommandDefinition($"""
            DROP SCHEMA IF EXISTS {Next} CASCADE;
            ALTER SCHEMA {Database.Live} RENAME TO {Next};
            ALTER SCHEMA {Previous} RENAME TO {Database.Live};
            ALTER SCHEMA {Next} RENAME TO {Previous};
            UPDATE core.build SET state = CASE state WHEN 'publié' THEN 'remplacé' ELSE 'publié' END
            WHERE id IN (SELECT id FROM core.build WHERE state IN ('publié', 'remplacé') ORDER BY id DESC LIMIT 2);
            """, transaction: transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    // Le verrou tient à la connexion : un programme tué le libère.
    private async Task<NpgsqlConnection> LockAsync(CancellationToken token)
    {
        var db = await database.OpenConnectionAsync(token);
        if (await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT pg_try_advisory_lock(@Lock)", new { Lock }, cancellationToken: token)))
            return db;
        await db.DisposeAsync();
        throw new BuildInProgressException();
    }

    private async Task ComputeAsync(NpgsqlConnection db, CancellationToken token)
    {
        Step("lire");
        var inputs = await Inputs.LoadAsync(db, token);
        await using var transaction = await db.BeginTransactionAsync(token);
        await db.ExecuteAsync(new CommandDefinition($"DROP SCHEMA IF EXISTS {Next} CASCADE", transaction: transaction, cancellationToken: token));
        await Database.CreateRebuiltAsync(db, transaction, Next, token);

        Step("personnes");
        // Une fiche par mention, en attendant le rapprochement.
        await WriteAsync("person", ["id", "name", "given_names", "family_name", "usage_name", "level"],
            inputs.People.Select(p => new object?[] { Card(p.Id), p.RawName, p.GivenNames, p.FamilyName, p.UsageName, "établi" }));
        await WriteAsync("person_member", ["mention_id", "person_id", "level", "reasons"],
            inputs.People.Select(p => new object?[] { p.Id, Card(p.Id), "établi", Array.Empty<string>() }));

        Step("organismes");
        await WriteAsync("org", ["id", "name", "kind", "identified"],
            inputs.Organizations.Select(o => new object?[] { Card(o.Id), o.Label, o.Kind, o.Identifiers.Length > 0 }));
        await WriteAsync("org_member", ["mention_id", "org_id", "level", "reasons"],
            inputs.Organizations.Select(o => new object?[] { o.Id, Card(o.Id), "établi", Array.Empty<string>() }));
        await transaction.CommitAsync(token);

        Task WriteAsync(string table, string[] columns, IEnumerable<object?[]> rows) =>
            Database.CopyAsync(db, $"{Next}.{table}", columns, rows, token);
        static Guid Card(Guid mention) => Ids.From("fiche", mention.ToString());
    }
}
