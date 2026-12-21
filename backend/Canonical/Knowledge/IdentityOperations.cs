using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityOperations(NpgsqlDataSource dataSource)
{
    internal const string ResolutionLock = "SELECT pg_advisory_xact_lock(501794120947239668)";

    internal sealed record ReconciliationResult(bool Changed, int ProviderSources, int Offices, int HolderNames);

    internal static async Task RecheckExclusionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            SELECT set_config('demotrack.fact_origin','identity_exclusion',true);
            SELECT knowledge.recheck_registry_careers('identity_exclusion');
            """, transaction: transaction, cancellationToken: token));
        await IdentityProjection.RecheckDocumentaryLinksAsync(connection, transaction, ProjectionChange.Anchors, "identity_exclusion", token);
    }

    // All witnesses are already in the accepted and published stock. The
    // existing rule evaluators retain their own admissibility and scope checks.
    public async Task<ReconciliationResult> ReconcileAsync(CancellationToken token, bool scheduled = false)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.reconcile");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, cancellationToken: token);
        await connection.ExecuteAsync(Command(ResolutionLock));
        await connection.ExecuteAsync(Command("SELECT set_config('demotrack.fact_origin','startup_recheck',true)"));
        var sources = (await connection.QueryAsync<string>(Command("""
            SELECT DISTINCT batch.source
            FROM knowledge.maintained_batch batch
            JOIN ingestion.person_observation p ON p.batch_id = batch.id
            WHERE p.identifier_authority IS NOT NULL AND batch.scope = ''
            ORDER BY 1
            """))).ToArray();
        foreach (var source in sources)
            await connection.ExecuteAsync(Command("SELECT knowledge.reconcile_provider_people(@source)", new { source }));
        await connection.ExecuteAsync(Command("SELECT knowledge.recheck_provider_links('startup_recheck')"));
        var offices = (await connection.QueryAsync<string>(Command("""
            SELECT DISTINCT representative FROM knowledge.reconciliation_candidate_evidence
            WHERE (visibility_scope, target_kind, block_kind) = ('public','assignment','cited-assignment')
            ORDER BY 1
            """))).ToArray();
        foreach (var batch in offices.Chunk(100))
            await connection.ExecuteAsync(Command("SELECT knowledge.reconcile_assignments(@batch)", new { batch }));
        var names = (await connection.QueryAsync<string>(Command("""
            SELECT DISTINCT normalized_name FROM ingestion.official_holder_attestation ORDER BY 1
            """))).ToArray();
        foreach (var batch in names.Chunk(100))
            await connection.ExecuteAsync(Command("SELECT knowledge.reconcile_holders(@batch, 'startup_recheck')", new { batch }));

        await connection.ExecuteAsync(Command("SELECT knowledge.recheck_registry_careers('startup_recheck')"));
        await IdentityProjection.RecheckDocumentaryLinksAsync(connection, transaction, ProjectionChange.Anchors,
            "deferred_recheck", token);
        var changed = await connection.QuerySingleAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM knowledge.identity_candidate WHERE changed_in = pg_current_xact_id_if_assigned())
                OR EXISTS (SELECT FROM knowledge.government_dossier_resolution WHERE changed_in = pg_current_xact_id_if_assigned())
            """));
        var result = new ReconciliationResult(changed, sources.Length, offices.Length, names.Length);
        await connection.ExecuteAsync(Command("""
            INSERT INTO knowledge.identity_reconciliation_run (scheduled, changed, provider_sources, offices, holder_names)
            VALUES (@scheduled, @Changed, @ProviderSources, @Offices, @HolderNames)
            """, new { scheduled, result.Changed, result.ProviderSources, result.Offices, result.HolderNames }));
        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.identity.changed", changed);
        return result;
    }
}
