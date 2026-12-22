using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record IdentityReviewSession(NpgsqlConnection Db, NpgsqlTransaction Tx, CancellationToken Token)
{
    internal IdentityReconciliationRepository Repository { get; } = new(Db, Tx, Token);

    // Dependents observe changed_in for this transaction only.
    internal async Task<bool> RecheckDependentsAsync(string origin)
    {
        if (!await Repository.ChangedAsync())
            return false;

        await Repository.RecheckAffectedCareersAsync();
        await IdentityProjection.RecheckDocumentaryLinksAsync(Db, Tx, ProjectionChange.Anchors,
            origin, Token);
        return true;
    }

    internal CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, Tx, cancellationToken: Token);
}

// The family owns the meaning of its generation, evidence deadline and
// delivery snapshot. Only the family that captured a snapshot can settle it.
internal sealed record IdentityReviewWindow(long Inputs, DateTime? ExpiresAt = null, string? Pending = null);

internal abstract class IdentityReviewFamily(string kind, string scope, string initialPhase)
{
    internal string Kind { get; } = kind;
    internal string Scope { get; } = scope;
    internal string InitialPhase { get; } = initialPhase;

    internal abstract Task<IdentityReviewWindow?> InspectAsync(IdentityReviewSession session, DateTime startedAt);
    internal abstract Task<bool> AdvanceAsync(IdentityReviewSession session, IdentitySweep sweep);
    internal abstract Task AcknowledgeAsync(IdentityReviewSession session, IdentitySweep sweep);
}
