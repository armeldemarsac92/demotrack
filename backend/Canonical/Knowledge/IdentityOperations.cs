using System.Diagnostics;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityOperations(NpgsqlDataSource dataSource, ILogger<IdentityOperations>? logger = null,
    IEnumerable<IdentityReviewFamily>? localFamilies = null)
{
    private const string ResolutionKey = "501794120947239668";
    internal const string ResolutionLock = "SELECT pg_advisory_xact_lock(" + ResolutionKey + ")";
    internal const string TryResolutionLock = "SELECT pg_try_advisory_xact_lock(" + ResolutionKey + ")";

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

    private static readonly IdentityRules Rules = new();

    internal async Task<ReconciliationResult> ReconcileAsync(CancellationToken token)
    {
        var manual = new IdentitySweep();
        foreach (var family in localFamilies ?? [])
        {
            var local = new IdentitySweep { Phase = family.InitialPhase };
            while (await ReconcileUnitAsync(family, local, token))
                token.ThrowIfCancellationRequested();
            manual.Changed |= local.Changed;
        }

        while (await ReconcileUnitAsync(Rules, manual, token))
            token.ThrowIfCancellationRequested();
        return new ReconciliationResult(manual.Changed, manual.ProviderSources, manual.Offices, manual.HolderNames);
    }

    internal Task<bool> ReconcileNextAsync(CancellationToken token) => ReviewNextAsync(Rules, token);

    internal Task<bool> ReviewNextAsync(IdentityReviewFamily family, CancellationToken token) =>
        ReconcileUnitAsync(family, null, token);

    private async Task<bool> ReconcileUnitAsync(IdentityReviewFamily family, IdentitySweep? manual, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.reconcile");
        activity?.SetTag("demotrack.identity.family", family.Kind);
        var scheduled = manual is null;
        await using var db = await dataSource.OpenConnectionAsync(token);
        if (scheduled)
            await IdentityReconciliationRepository.EnsureAsync(db, family, token);
        await using var tx = await db.BeginTransactionAsync(token);
        var session = new IdentityReviewSession(db, tx, token);
        var repository = session.Repository;
        var sweep = manual ?? await repository.ClaimAsync(family);
        if (sweep is null)
            return false;
        if (!sweep.Started)
        {
            var window = await family.InspectAsync(session, sweep.StartedAt);
            if (window is null || (scheduled && !sweep.Due && sweep.Inputs == window.Inputs && window.Pending is null))
                return false;
            sweep.Started = true;
            sweep.Inputs = window.Inputs;
            sweep.Pending = window.Pending;
            sweep.ExpiresAt = window.ExpiresAt;
        }

        var phase = sweep.Phase;
        var started = Stopwatch.GetTimestamp();
        if (!await repository.LockAsync(scheduled))
            return true;
        var acquired = Stopwatch.GetTimestamp();
        await repository.StartAsync();
        var more = await family.AdvanceAsync(session, sweep);
        // Dependents observe changed_in for this transaction only.
        if (await repository.ChangedAsync())
        {
            await repository.RecheckAffectedCareersAsync();
            await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, ProjectionChange.Anchors,
                "deferred_recheck", token);
            sweep.Changed = true;
        }

        if (scheduled && more)
            await repository.SaveAsync(family, sweep);
        else if (scheduled)
        {
            await family.AcknowledgeAsync(session, sweep);
            await repository.FinishAsync(family, sweep);
        }
        else if (!more && family == Rules)
            await repository.RecordRunAsync(sweep, scheduled: false);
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
        return more;
    }
}
