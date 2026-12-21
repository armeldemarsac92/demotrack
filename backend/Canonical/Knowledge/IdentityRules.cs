using Dapper;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityRules() : IdentityReviewFamily("identity", "", IdentitySweep.Identifiers)
{
    internal override async Task<IdentityReviewWindow?> InspectAsync(IdentityReviewSession session, DateTime startedAt)
    {
        var inputs = await session.Db.ExecuteScalarAsync<long>(session.Command(
            "SELECT knowledge.identity_review_inputs(@ConsumerName)", new { IdentityProjection.ConsumerName }));
        return new IdentityReviewWindow(inputs);
    }

    internal override async Task<bool> AdvanceAsync(IdentityReviewSession session, IdentitySweep sweep)
    {
        var more = await sweep.AdvanceAsync(session.Repository);
        if (!more && !await session.Repository.ChangedAsync())
            await IdentityProjection.RecheckDocumentaryLinksAsync(session.Db, session.Tx, ProjectionChange.Anchors,
                "deferred_recheck", session.Token);
        return more;
    }

    internal override Task AcknowledgeAsync(IdentityReviewSession session, IdentitySweep sweep) =>
        session.Repository.RecordRunAsync(sweep, scheduled: true);
}
