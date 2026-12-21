using Dapper;

namespace Demotrack.Canonical.Knowledge;

internal sealed class FilingIdentityReview() : IdentityReviewFamily("official-declaration", "parliament", "Declarations")
{
    internal override Task<IdentityReviewWindow?> InspectAsync(IdentityReviewSession session, DateTime startedAt) =>
        session.Db.QuerySingleOrDefaultAsync<IdentityReviewWindow>(session.Command("""
            SELECT knowledge.identity_review_inputs(@ConsumerName) AS "Inputs",
                   knowledge.next_declaration_expiry(@startedAt) AS "ExpiresAt",
                   knowledge.pending_declaration_checks()::text AS "Pending"
            FROM knowledge.declaration_review_window WHERE active
            """, new { IdentityProjection.ConsumerName, startedAt }));

    internal override async Task<bool> AdvanceAsync(IdentityReviewSession session, IdentitySweep sweep)
    {
        var page = (await session.Db.QueryAsync<Guid>(session.Command("""
            SELECT alias_id FROM knowledge.declaration_review_key
            WHERE @LastKey::uuid IS NULL OR alias_id > @LastKey::uuid
            ORDER BY alias_id LIMIT @size
            """, new { sweep.LastKey, size = IdentitySweep.PageSize + 1 }))).ToArray();
        var more = page.Length > IdentitySweep.PageSize;
        var keys = more ? page[..IdentitySweep.PageSize] : page;
        await new FilingIdentity(session.Db, session.Tx, session.Token).RecheckAsync("startup_recheck", keys);

        sweep.LastKey = more ? keys[^1].ToString() : null;
        return more;
    }

    internal override Task AcknowledgeAsync(IdentityReviewSession session, IdentitySweep sweep) =>
        sweep.Pending is null ? Task.CompletedTask :
            new FilingIdentityRepository(session.Db, session.Tx, session.Token).AcknowledgeAsync(sweep.Pending);
}
