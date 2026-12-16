using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class PostgreSqlMigrator(NpgsqlDataSource dataSource)
{
    private const string ResourcePrefix = "Canonical.Migrations.";

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            SELECT pg_advisory_xact_lock(501794120947239667);
            CREATE SCHEMA IF NOT EXISTS operations;
            CREATE TABLE IF NOT EXISTS operations.schema_migration (
                filename text PRIMARY KEY,
                sha256 text NOT NULL,
                applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            """, transaction: transaction, cancellationToken: cancellationToken));

        var assembly = typeof(PostgreSqlMigrator).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        if (resources.Length == 0)
        {
            throw new InvalidOperationException("Aucune migration PostgreSQL incorporée.");
        }

        foreach (var resource in resources)
        {
            var filename = resource[ResourcePrefix.Length..];
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var sql = await reader.ReadToEndAsync(cancellationToken);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            var current = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT sha256 FROM operations.schema_migration WHERE filename = @filename",
                new { filename }, transaction, cancellationToken: cancellationToken));

            if (current == sha256)
            {
                continue;
            }

            if (current is not null)
            {
                throw new InvalidOperationException($"La migration {filename} déjà appliquée a été modifiée.");
            }

            await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction,
                commandTimeout: 120, cancellationToken: cancellationToken));
            // The same normalization as live delivery, including already published unscoped archives.
            if (filename == "482_cited_assignments.sql")
                await DocumentedAssignments.IndexAsync(connection, transaction, null, null, cancellationToken);

            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO operations.schema_migration (filename, sha256) VALUES (@filename, @sha256)",
                new { filename, sha256 }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
