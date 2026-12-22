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
    private const string FilingEditions = "524zja_filing_editions.sql";
    private const string FilingRepublications = "524zo_filing_republications.sql";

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
        var installed = (await connection.QueryAsync<(string Filename, string Sha256)>(new CommandDefinition(
            "SELECT filename, sha256 FROM operations.schema_migration", transaction: transaction,
            cancellationToken: cancellationToken))).ToDictionary(row => row.Filename, row => row.Sha256, StringComparer.Ordinal);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            if (resource.EndsWith(otherSchema, StringComparison.Ordinal))
                continue;
            var filename = resource[ResourcePrefix.Length..];
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var sql = await reader.ReadToEndAsync(cancellationToken);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            if (installed.TryGetValue(filename, out var current))
            {
                if (current != sha256)
                    throw new InvalidOperationException($"La migration {filename} déjà appliquée a été modifiée.");

                continue;
            }

            if (applied.Count == 0)
                await AcquireLocksAsync(connection, transaction, installed, cancellationToken);

            await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, commandTimeout: 120,
                cancellationToken: cancellationToken));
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
        if (applied.Contains(FilingEditions))
            await new FilingMigration(connection, transaction, cancellationToken).ApplyAsync(
                AssociationAccountObservations.Source, "account-deposits-v1",
                AssociationAccountObservations.NativeRevision);
        if (applied.Contains("524zm_presence_review.sql"))
            await new RegisterIdentities(connection, transaction, cancellationToken).RecheckExistingPresenceAsync();
        if (applied.Contains(FilingRepublications))
            await new FilingNoticeReview(connection, transaction, cancellationToken).RestoreAsync();

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task AcquireLocksAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        IReadOnlyDictionary<string, string> installed, CancellationToken token)
    {
        // A withdrawal or correction can write these tables before resolution.
        // Lock only existing tables that this upgrade will alter.
        var tables = "";
        if (installed.ContainsKey("524f_person_birth_dates.sql") && !installed.ContainsKey(BirthAttestations))
            tables += "LOCK TABLE ingestion.person_birth_date IN ACCESS EXCLUSIVE MODE; ";
        if (installed.ContainsKey(FilingEditions) &&
            (!installed.ContainsKey("524zjd_filing_closure.sql") || !installed.ContainsKey("524zje_filing_notice.sql") ||
             !installed.ContainsKey(FilingRepublications)))
            tables += "LOCK TABLE ingestion.filing_edition IN ACCESS EXCLUSIVE MODE; ";

        if (tables.Length == 0)
        {
            await db.ExecuteAsync(new CommandDefinition(IdentityOperations.ResolutionLock, transaction: tx,
                cancellationToken: token));
            return;
        }

        // A projector holding resolution may need a table. Release the table
        // before waiting, then release resolution before taking the table again.
        const string point = "migration_locks";
        await tx.SaveAsync(point, token);
        var resolution = new CommandDefinition(IdentityOperations.ResolutionLock, transaction: tx,
            commandTimeout: 120, cancellationToken: token);
        var acquire = new CommandDefinition(tables + IdentityOperations.TryResolutionLock,
            transaction: tx, commandTimeout: 120, cancellationToken: token);
        while (!await db.ExecuteScalarAsync<bool>(acquire))
        {
            await tx.RollbackAsync(point, token);
            await db.ExecuteAsync(resolution);
            await tx.RollbackAsync(point, token);
        }
        await tx.ReleaseAsync(point, token);
    }
}
