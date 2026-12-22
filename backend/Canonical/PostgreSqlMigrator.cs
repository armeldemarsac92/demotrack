using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class PostgreSqlMigrator(NpgsqlDataSource dataSource)
{
    private const string ResourcePrefix = "Canonical.Migrations.";
    private const string BirthAttestations = "524za_birth_attestations.sql";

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

        // Restored databases register projection readers in a catalogue.
        // New installations expose those same reads directly as queries.
        var hasCatalogue = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL",
            transaction: transaction, cancellationToken: cancellationToken));
        var otherSchema = hasCatalogue ? ".fresh.sql" : ".legacy.sql";
        var applied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            if (resource.EndsWith(otherSchema, StringComparison.Ordinal))
                continue;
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

            // Projectors take the resolution lock before writing decisions.
            // Keep the same order before DDL and in-transaction repairs.
            if (applied.Count == 0)
                await connection.ExecuteAsync(new CommandDefinition(IdentityOperations.ResolutionLock,
                    transaction: transaction, cancellationToken: cancellationToken));

            var command = new CommandDefinition(sql, transaction: transaction, commandTimeout: 120,
                cancellationToken: cancellationToken);
            if (filename == BirthAttestations)
                await BirthAttestationMigration.ApplySchemaAsync(connection, transaction, command, cancellationToken);
            else
                await connection.ExecuteAsync(command);
            if (filename == "524za_organization_identifiers.sql")
                await OrganizationIdentifiers.BackfillAsync(connection, transaction, cancellationToken);
            if (filename == "524zab_client_identifiers.sql")
                await LobbyingClientIdentifiers.BackfillAsync(connection, transaction, cancellationToken);
            applied.Add(filename);
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO operations.schema_migration (filename, sha256) VALUES (@filename, @sha256)",
                new { filename, sha256 }, transaction, cancellationToken: cancellationToken));
        }

        // Current projectors read the complete schema, even when upgrading
        // several releases in one transaction. Reconcile only after its views exist.
        if (applied.Contains(BirthAttestations))
            await BirthAttestationMigration.RestoreAsync(connection, transaction, cancellationToken);
        if (applied.Any(name => name.StartsWith("524zd_legal_unit_links.", StringComparison.Ordinal)))
            await new LegalUnitProjection(connection, transaction, cancellationToken).BackfillAsync();
        if (applied.Contains("524zja_filing_editions.sql"))
            await new FilingMigration(connection, transaction, cancellationToken).ApplyAsync(
                AssociationAccountObservations.Source, "account-deposits-v1",
                AssociationAccountObservations.NativeRevision);
        if (applied.Contains("524zm_presence_review.sql"))
            await new RegisterIdentities(connection, transaction, cancellationToken).RecheckExistingPresenceAsync();

        await transaction.CommitAsync(cancellationToken);
    }
}
