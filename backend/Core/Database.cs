using Demotrack.Core.Build;
using System.Reflection;
using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Core;

// Le schéma tient dans un seul fichier, schema.sql, sans migrations numérotées.
internal static class Database
{
    internal const string Live = "live";
    private const string Separator = "\n-- RECONSTRUIT\n";
    private static readonly string[] Parts = Read().Split(Separator, 2);

    internal static NpgsqlDataSource Open(IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Demotrack");
        return string.IsNullOrWhiteSpace(connection)
            ? throw new InvalidOperationException("Configurer ConnectionStrings__Demotrack.")
            : NpgsqlDataSource.Create(connection);
    }

    // Idempotent : une base vide devient prête, une base prête ne change pas.
    internal static async Task PrepareAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var connection = await database.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(Parts[0], transaction: transaction, cancellationToken: token));
        // Une base plus ancienne n'a pas cette colonne. La demande bloquerait les lectures en cours : elle n'est faite qu'une fois.
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT FROM pg_attribute WHERE attrelid = 'core.activity'::regclass AND attname = 'until_build')", transaction: transaction, cancellationToken: token)))
            await connection.ExecuteAsync(new CommandDefinition("""
                ALTER TABLE core.activity ADD COLUMN IF NOT EXISTS since_build bigint NOT NULL DEFAULT 0, ADD until_build bigint;
                ALTER TABLE core.participation ADD COLUMN IF NOT EXISTS since_build bigint NOT NULL DEFAULT 0, ADD until_build bigint
                """,
                transaction: transaction, cancellationToken: token));
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT to_regnamespace(@Live) IS NOT NULL", new { Live }, transaction, cancellationToken: token)))
            await CreateRebuiltAsync(connection, transaction, Live, token);
        // Un chemin et un retrait lisent ces colonnes et cette table avant le prochain calcul, dans la version en ligne comme dans la précédente.
        foreach (var schema in await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT n.nspname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = 'edge' AND n.nspname IN ('live', 'previous')
                AND to_regclass(n.nspname || '.role_held') IS NULL
            """, transaction: transaction, cancellationToken: token)))
            await connection.ExecuteAsync(new CommandDefinition($"""
                ALTER TABLE {schema}.edge ADD COLUMN IF NOT EXISTS activity_id uuid, ADD COLUMN IF NOT EXISTS recent uuid[], ADD COLUMN IF NOT EXISTS shared integer,
                    ADD COLUMN IF NOT EXISTS from_roles text[], ADD COLUMN IF NOT EXISTS to_roles text[], ADD COLUMN IF NOT EXISTS level text,
                    ADD COLUMN IF NOT EXISTS from_crowded boolean NOT NULL DEFAULT false, ADD COLUMN IF NOT EXISTS to_crowded boolean NOT NULL DEFAULT false,
                    ADD COLUMN IF NOT EXISTS counts integer[], ADD COLUMN IF NOT EXISTS years integer[] NOT NULL DEFAULT ARRAY[]::integer[];
                UPDATE {schema}.edge SET recent = coalesce(recent, ARRAY[activity_id]), counts = ARRAY[shared], years = ARRAY[0] WHERE activity_id IS NOT NULL AND counts IS NULL;
                ALTER TABLE {schema}.episode ADD COLUMN IF NOT EXISTS years integer[] NOT NULL DEFAULT ARRAY[]::integer[];
                SET LOCAL search_path TO {schema};
                {RolesTable}
                SET LOCAL search_path TO DEFAULT;
                {Edges.Crowds(schema)}
                DROP TABLE crowd
                """, transaction: transaction, cancellationToken: token));
        // Une fiche se lit et une pièce se retire avant le prochain calcul : le secteur d'une ancienne version attend, sans niveau ni pièce.
        foreach (var schema in await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT n.nspname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = 'org' AND n.nspname IN ('live', 'previous')
                AND NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid = c.oid AND attname = 'sector_proof')
            """, transaction: transaction, cancellationToken: token)))
            await connection.ExecuteAsync(new CommandDefinition($"""
                ALTER TABLE {schema}.org ADD sector_level text, ADD sector_reason text, ADD sector_proof uuid;
                UPDATE {schema}.org SET sector = NULL
                """, transaction: transaction, cancellationToken: token));
        // Une fiche montre les noms de ses mentions : une ancienne version les reprend des mentions elles-mêmes.
        foreach (var schema in await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT n.nspname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = 'org_member' AND n.nspname IN ('live', 'previous')
                AND NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid = c.oid AND attname = 'label')
            """, transaction: transaction, cancellationToken: token)))
            await connection.ExecuteAsync(new CommandDefinition($"""
                ALTER TABLE {schema}.org_member ADD label text;
                UPDATE {schema}.org_member k SET label = coalesce((SELECT label FROM core.org_mention WHERE id = k.mention_id), '');
                ALTER TABLE {schema}.org_member ALTER label SET NOT NULL
                """, transaction: transaction, commandTimeout: 0, cancellationToken: token));
        // La liste des passages se lit avant le prochain calcul : elle est remplie tout de suite.
        foreach (var schema in await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT n.nspname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = 'episode' AND n.nspname IN ('live', 'previous')
                AND to_regclass(n.nspname || '.passage') IS NULL
            """, transaction: transaction, cancellationToken: token)))
            await connection.ExecuteAsync(new CommandDefinition($"""
                SET LOCAL search_path TO {schema};
                {PassagesTable}
                SET LOCAL search_path TO DEFAULT;
                {Moves.Write(schema)}
                """, transaction: transaction, commandTimeout: 0, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    private static string RolesTable => Parts[1][Table("role_held")..Table("passage")];
    private static string PassagesTable => Parts[1][Table("passage")..Table("search_entry")];
    private static int Table(string name) => Parts[1].IndexOf($"CREATE TABLE {name}", StringComparison.Ordinal);

    internal static Task CreateRebuiltAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema,
        CancellationToken token)
    {
        var name = new NpgsqlCommandBuilder().QuoteIdentifier(schema);
        return connection.ExecuteAsync(new CommandDefinition(
            $"CREATE SCHEMA {name}; SET LOCAL search_path TO {name}; {Parts[1]}; SET LOCAL search_path TO DEFAULT;",
            transaction: transaction, cancellationToken: token));
    }

    internal static async Task CopyAsync(NpgsqlConnection connection, string table, string[] columns, IEnumerable<object?[]> rows,
        CancellationToken token)
    {
        await using var writer = await connection.BeginBinaryImportAsync(
            $"COPY {table} ({string.Join(", ", columns)}) FROM STDIN (FORMAT binary)", token);
        // Quand tout est envoyé, PostgreSQL finit ses contrôles et ses index : sur le Journal officiel entier, plus que les 30 secondes d'usage.
        writer.Timeout = TimeSpan.Zero;
        foreach (var row in rows)
        {
            await writer.StartRowAsync(token);
            foreach (var value in row)
                await (value switch
                {
                    null => writer.WriteNullAsync(token),
                    Json json => writer.WriteAsync(json.Text, NpgsqlDbType.Jsonb, token),
                    // PostgreSQL refuse le caractère nul.
                    string text => writer.WriteAsync(text.Replace("\0", ""), NpgsqlDbType.Text, token),
                    string[] texts => writer.WriteAsync(texts, NpgsqlDbType.Array | NpgsqlDbType.Text, token),
                    int[] numbers => writer.WriteAsync(numbers, NpgsqlDbType.Array | NpgsqlDbType.Integer, token),
                    Guid id => writer.WriteAsync(id, NpgsqlDbType.Uuid, token),
                    DateOnly date => writer.WriteAsync(date, NpgsqlDbType.Date, token),
                    decimal number => writer.WriteAsync(number, NpgsqlDbType.Numeric, token),
                    double number => writer.WriteAsync(number, NpgsqlDbType.Double, token),
                    float number => writer.WriteAsync(number, NpgsqlDbType.Real, token),
                    bool flag => writer.WriteAsync(flag, NpgsqlDbType.Boolean, token),
                    _ => throw new InvalidOperationException($"Type inattendu : {value.GetType()}.")
                });
        }
        await writer.CompleteAsync(token);
    }

    private static string Read()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Core.schema.sql")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed record Json(string Text);

// Un verrou tenu par une session PostgreSQL. Un programme tué le libère ; un programme qui finit doit le rendre,
// car sa connexion retourne au réservoir sans que la session s'arrête.
internal sealed class SessionLock : IAsyncDisposable
{
    private readonly NpgsqlConnection db;
    private readonly long key;
    private SessionLock(NpgsqlConnection db, long key) => (this.db, this.key) = (db, key);

    // Vide si un autre programme le tient.
    internal static async Task<SessionLock?> TakeAsync(NpgsqlConnection db, long key, CancellationToken token) =>
        await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT pg_try_advisory_lock(@key)", new { key }, cancellationToken: token)) ? new(db, key) : null;

    public async ValueTask DisposeAsync()
    {
        // Une connexion perdue a déjà rendu le verrou.
        if (db.State == System.Data.ConnectionState.Open)
            await db.ExecuteAsync("SELECT pg_advisory_unlock(@key)", new { key });
    }
}
