using System.Diagnostics;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityOperations(NpgsqlDataSource dataSource, ILogger<IdentityOperations>? logger = null)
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

    internal async Task<ReconciliationResult> ReconcileAsync(CancellationToken token)
    {
        var manual = new IdentitySweep();
        while (await ReconcileUnitAsync(manual, false, token))
            token.ThrowIfCancellationRequested();
        return new ReconciliationResult(manual.Changed, manual.ProviderSources, manual.Offices, manual.HolderNames);
    }

    internal Task<bool> ReconcileNextAsync(CancellationToken token) => ReconcileUnitAsync(null, false, token);

    internal Task<bool> RecheckPublishedProofsAsync(CancellationToken token) => ReconcileUnitAsync(null, true, token);

    private async Task<bool> ReconcileUnitAsync(IdentitySweep? manual, bool localOnly, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.reconcile");
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var repository = new IdentityReconciliationRepository(db, tx, token);
        var scheduled = manual is null;
        var sweep = manual ?? await repository.ClaimAsync(localOnly);
        if (sweep is null)
            return false;

        var phase = sweep.Phase;
        var started = Stopwatch.GetTimestamp();
        if (!await repository.LockAsync(scheduled))
            return true;
        var acquired = Stopwatch.GetTimestamp();
        await repository.StartAsync();
        if (sweep.LocalProofs && sweep.LastKey is null)
            await repository.BeginProofReviewAsync();
        var more = await sweep.AdvanceAsync(repository);
        // Dependents observe changed_in for this transaction only. Finish
        // them before committing the unit, even if a later page fails.
        var changed = await repository.ChangedAsync();
        if (changed || (!more && !sweep.LocalProofs))
        {
            if (changed && phase != IdentitySweep.Careers)
                await repository.RecheckAffectedCareersAsync();
            await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, ProjectionChange.Anchors,
                "deferred_recheck", token);
            sweep.Changed |= await repository.ChangedAsync();
        }

        if (!more)
            await repository.FinishAsync(sweep, scheduled);
        else if (scheduled)
            await repository.SaveAsync(sweep);
        await tx.CommitAsync(token);

        var duration = Stopwatch.GetElapsedTime(acquired);
        var wait = Stopwatch.GetElapsedTime(started, acquired);
        activity?.SetTag("demotrack.identity.phase", phase);
        activity?.SetTag("demotrack.identity.changed", sweep.Changed);
        activity?.SetTag("demotrack.identity.lock_wait_ms", wait.TotalMilliseconds);
        activity?.SetTag("demotrack.identity.lock_held_ms", duration.TotalMilliseconds);
        if (scheduled)
            logger?.LogInformation(
            "Réexamen {Phase} planifié {Scheduled}, acquisition {WaitMs} ms, traitement {WorkMs} ms, modification {Changed}, suite {More}",
            phase, scheduled, wait.TotalMilliseconds, duration.TotalMilliseconds, sweep.Changed, more);
        return more || (sweep.LocalProofs && !localOnly);
    }
}
