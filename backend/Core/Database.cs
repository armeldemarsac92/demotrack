using System.Reflection;
using Dapper;
using Npgsql;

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
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT to_regnamespace(@Live) IS NOT NULL", new { Live }, transaction, cancellationToken: token)))
            await CreateRebuiltAsync(connection, transaction, Live, token);
        await transaction.CommitAsync(token);
    }

    internal static Task CreateRebuiltAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema,
        CancellationToken token)
    {
        var name = new NpgsqlCommandBuilder().QuoteIdentifier(schema);
        return connection.ExecuteAsync(new CommandDefinition(
            $"CREATE SCHEMA {name}; SET LOCAL search_path TO {name}; {Parts[1]}; SET LOCAL search_path TO DEFAULT;",
            transaction: transaction, cancellationToken: token));
    }

    private static string Read()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Core.schema.sql")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
