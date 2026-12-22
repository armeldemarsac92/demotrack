using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal static class ReissuedEvidence
{
    internal sealed record Release(long CurrentRevision, string Version, DateTime CollectedAt, DateTime? UpdatedAt);

    // Keep the receipt of the original publication. A separate attachment must
    // be the exact same document. For a remapped export, compare its contents,
    // bibliographic data and typed observations without their storage keys.
    private sealed record Piece(long Revision, long? Attachment, string Evidence, string Details, string? Period,
        string ExternalId, string Url, string Sha256, string Title, string Producer, string License, string? PublishedOn,
        string Version, DateTime CollectedAt, DateTime? UpdatedAt);

    internal static async Task<Release?> FindAsync(Npgsql.NpgsqlDataSource database, string source,
        long revision, string key, CancellationToken token)
    {
        var readMapping = SourceCatalog.Find(source)?.ReadMappingRevision;
        var pieces = await CanonicalDirectoryReads.ReadRowsAsync<Piece>(database, """
            SELECT b.revision, link.document_id AS Attachment,
                   (to_jsonb(o) - '{batch_id,id}'::text[])::text AS Evidence,
                   (coalesce(to_jsonb(p), to_jsonb(org), to_jsonb(role)) - '{batch_id,observation_id}'::text[])::text AS Details,
                   (to_jsonb(period) - 'observation_id')::text AS Period,
                   doc.external_id AS ExternalId, doc.url, doc.sha256, doc.title, doc.producer, doc.license,
                   doc.published_on::text AS PublishedOn, doc.version, doc.collected_at AS CollectedAt,
                   doc.provider_updated_at AS UpdatedAt
            FROM knowledge.source_projection current
            JOIN ingestion.batch b ON b.source = current.source AND b.revision IN (@revision, current.revision)
            JOIN knowledge.snapshot_publication released ON released.batch_id = b.id
            JOIN ingestion.public_observation o ON o.batch_id = b.id AND o.external_id = @key
            LEFT JOIN ingestion.observation_document link ON link.observation_id = o.id
            JOIN ingestion.document doc ON doc.id = coalesce(link.document_id, b.document_id)
            LEFT JOIN ingestion.person_observation p ON p.observation_id = o.id
            LEFT JOIN ingestion.organization_observation org ON org.observation_id = o.id
            LEFT JOIN ingestion.position_observation role ON role.observation_id = o.id
            LEFT JOIN ingestion.mandate_period period ON period.observation_id = o.id
            WHERE current.source = @source AND current.revision > @revision AND b.publication_scope = ''
              AND o.kind IN ('position', 'person', 'organization')
              AND ((link.document_id IS NOT NULL AND o.assertion_kind = 'official_record')
                OR (@versionedMapping AND link.document_id IS NULL))
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = doc.id)
            ORDER BY b.revision
            """, new { source, revision, key, versionedMapping = readMapping is not null }, token);

        if (pieces is not [var prior, var current] || prior.Revision != revision || prior.Details is null)
            return null;

        if (prior.Attachment is null && (readMapping is null || readMapping(prior.Version) <= 0 ||
            readMapping(prior.Version) >= readMapping(current.Version)))
            return null;

        var comparable = prior with
        {
            Revision = current.Revision,
            Version = current.Version,
            CollectedAt = current.CollectedAt,
            UpdatedAt = current.UpdatedAt
        };
        return comparable == current
            ? new Release(current.Revision, prior.Version, prior.CollectedAt, prior.UpdatedAt)
            : null;
    }
}
