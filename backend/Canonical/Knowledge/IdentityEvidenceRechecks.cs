using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityEvidenceRechecks(NpgsqlDataSource dataSource, ILogger<IdentityEvidenceRechecks> logger)
{
    internal Task<bool> AppointmentsAsync(CancellationToken token) => ReviewAsync(false, token);
    internal Task<bool> CitationsAsync(CancellationToken token) => ReviewAsync(true, token);

    private async Task<bool> ReviewAsync(bool citations, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.recheck");
        var family = citations ? "citation" : "appointment";
        activity?.SetTag("demotrack.proof.kind", family);
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var requests = new IdentityProofRequests(db, tx, token);
        if (!await new IdentityReconciliationRepository(db, tx, token).LockAsync(scheduled: true))
            return false;

        var citation = citations ? await requests.CitationAsync() : null;
        Guid[] owners = citations ? citation?.Peers ?? [] : await requests.AppointmentsAsync();
        if (citation is null && owners.Length == 0)
            return false;

        if (citation is null)
        {
            // Reserve only the people sharing an unprojected dependency.
            // Their independent neighbours must not inherit the delay.
            var pending = await requests.PendingOwnersAsync(owners);
            if (pending.Length > 0)
            {
                await requests.DeferAsync(pending, null);
                owners = owners.Except(pending).ToArray();
                if (owners.Length == 0)
                {
                    await tx.CommitAsync(token);
                    return true;
                }
            }
        }

        const string work = "identity_proof_recheck";
        await tx.SaveAsync(work, token);
        try
        {
            await db.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('demotrack.fact_origin','deferred_recheck',true)", transaction: tx, cancellationToken: token));
            if (citation is not null)
                await ReviewCitationAsync(requests, citation, db, tx, work, token);
            else
            {
                var waiting = await new AppointmentReview(db, tx, token).ApplyAsync(owners);
                await requests.SettleAsync(owners, waiting);
                var pending = await requests.PendingOwnersAsync(owners);
                if (pending.Length != 0)
                {
                    await tx.RollbackAsync(work, token);
                    await requests.DeferAsync(pending, null);
                }
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            await tx.RollbackAsync(work, token);
            var count = await requests.FailAsync(owners, citation);
            logger.LogWarning("Échec du réexamen des preuves {ProofKind} pour {Count} demandes ({Failure})",
                family, count, error is PostgresException pg ? pg.SqlState : error.GetType().Name);
        }
        await tx.CommitAsync(token);
        activity?.SetTag("demotrack.proof.requests", citations ? 1 : owners.Length);
        return true;
    }

    private async Task ReviewCitationAsync(IdentityProofRequests requests, IdentityProofRequests.Citation citation,
        NpgsqlConnection db, NpgsqlTransaction tx, string work, CancellationToken token)
    {
        var batches = await requests.CitationBatchesAsync(citation);
        if (batches.Length == 0)
        {
            // Peers identify affected people, not the evidence being reviewed.
            await requests.DeferMissingAsync(citation);
            logger.LogWarning("Réexamen différé en attente des pièces de la citation");
            return;
        }

        var change = new ProjectionChange(batches) { AffectedHolders = citation.Peers };
        async Task<bool> IsPendingAsync()
        {
            var pending = await requests.PendingEditionsAsync();
            return pending.Length > 0 &&
                await new CitationDependencies(db, tx).PublicationPendingAsync(change, pending, token);
        }

        if (!await IsPendingAsync())
        {
            // A newly discovered dependency can enqueue this scope again.
            await requests.TakeAsync(citation);
            await IdentityProjection.RecheckDependentLinksAsync(db, tx, change, "deferred_recheck", token);
            if (!await IsPendingAsync())
                return;
            await tx.RollbackAsync(work, token);
        }
        await requests.DeferAsync(citation.Peers, citation);
    }
}
