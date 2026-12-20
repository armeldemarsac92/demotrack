namespace Demotrack.Canonical;

internal static class ReissuedEvidence
{
    // A reference identifies a specific released proof, even when another
    // document changes the collection's revision. Compare the typed records
    // without their storage keys. The caller still checks current publication.
    private sealed record Piece(long Revision, long Document, string Evidence, string Details, string? Period);

    internal static async Task<long?> CurrentRevisionAsync(Npgsql.NpgsqlDataSource database, string source,
        long revision, string key, CancellationToken token)
    {
        var pieces = await CanonicalDirectoryReads.ReadRowsAsync<Piece>(database, """
            SELECT b.revision, link.document_id AS Document,
                   (to_jsonb(o) - '{batch_id,id}'::text[])::text AS Evidence,
                   (coalesce(to_jsonb(p), to_jsonb(org), to_jsonb(role)) - '{batch_id,observation_id}'::text[])::text AS Details,
                   (to_jsonb(period) - 'observation_id')::text AS Period
            FROM knowledge.source_projection current
            JOIN ingestion.batch b ON b.source = current.source AND b.revision IN (@revision, current.revision)
            JOIN knowledge.snapshot_publication released ON released.batch_id = b.id
            JOIN ingestion.public_observation o ON o.batch_id = b.id AND o.external_id = @key
            JOIN ingestion.observation_document link ON link.observation_id = o.id
            LEFT JOIN ingestion.person_observation p ON p.observation_id = o.id
            LEFT JOIN ingestion.organization_observation org ON org.observation_id = o.id
            LEFT JOIN ingestion.position_observation role ON role.observation_id = o.id
            LEFT JOIN ingestion.mandate_period period ON period.observation_id = o.id
            WHERE current.source = @source AND current.revision > @revision AND b.publication_scope = ''
              AND o.kind IN ('position', 'person', 'organization') AND o.assertion_kind = 'official_record'
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = link.document_id)
            ORDER BY b.revision
            """, new { source, revision, key }, token);

        if (pieces is not [var prior, var current] || prior.Revision != revision || prior.Details is null)
            return null;

        return prior with { Revision = current.Revision } == current ? current.Revision : null;
    }
}
