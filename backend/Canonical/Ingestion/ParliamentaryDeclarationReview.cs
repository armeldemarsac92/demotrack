using Dapper;
using Demotrack.Canonical.Knowledge;

namespace Demotrack.Canonical.Ingestion;

// The published HATVP/parliament proof rules and restored queue are transitional
// until their evidence can be represented as typed canonical proofs.
internal sealed class ParliamentaryDeclarationReview() : IdentityReviewFamily("official-declaration", "parliament", "Declarations")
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
        var page = (await session.Db.QueryAsync<string>(session.Command("""
            SELECT alias_id::text FROM knowledge.declaration_review_key
            WHERE @LastKey::uuid IS NULL OR alias_id > @LastKey::uuid
            ORDER BY alias_id LIMIT @size
            """, new { sweep.LastKey, size = IdentitySweep.PageSize + 1 }))).ToArray();
        var more = page.Length > IdentitySweep.PageSize;
        var keys = more ? page[..IdentitySweep.PageSize] : page;
        if (keys.Length > 0)
            await session.Db.ExecuteAsync(session.Command(
                "SELECT knowledge.recheck_declaration_links('startup_recheck', @keys::uuid[])", new { keys }));

        sweep.LastKey = more ? keys[^1] : null;
        return more;
    }

    internal override Task AcknowledgeAsync(IdentityReviewSession session, IdentitySweep sweep) =>
        session.Db.ExecuteAsync(session.Command(
            "SELECT knowledge.complete_declaration_checks(@Pending::jsonb)", new { sweep.Pending }));
}
