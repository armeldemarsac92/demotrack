using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class BiographyIdentifierOrigins
{
    private sealed record IdentifierPiece(long RoleId, long DocumentId, string Siren, string Source, string DocumentKey,
        string Url, string? RecordUrl, string Locator);

    private static readonly Dictionary<string, Func<IdentifierPiece, AttestationOrigin?>> Adapters = new(StringComparer.Ordinal)
    {
        ["bodacc"] = Bodacc,
        ["comptes-associations"] = AssociationAccounts
    };

    // The attachment has already verified the identifier in its own record.
    // Recover the origin from the native record, never from the biography's publisher.
    private static AttestationOrigin? Bodacc(IdentifierPiece piece) =>
        !string.IsNullOrWhiteSpace(piece.DocumentKey) && !string.IsNullOrWhiteSpace(piece.Locator) &&
        piece.Url.StartsWith("https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records?", StringComparison.Ordinal) &&
        piece.RecordUrl == "https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:" + piece.DocumentKey
            ? new("registre:bodacc", piece.DocumentKey, IsOriginal: true) : null;

    private static AttestationOrigin? AssociationAccounts(IdentifierPiece piece) =>
        !string.IsNullOrWhiteSpace(piece.DocumentKey) && piece.Locator.Contains("dca_siren", StringComparison.Ordinal) &&
        piece.Url.StartsWith("https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records/", StringComparison.Ordinal)
            ? new("declarant:siren:" + piece.Siren, piece.DocumentKey, IsOriginal: true) : null;

    internal static async Task RestoreAsync(NpgsqlConnection db, NpgsqlTransaction tx, long? role, CancellationToken token)
    {
        var records = await db.QueryAsync<IdentifierPiece>(new CommandDefinition("""
            SELECT attachment.role_observation_id AS "RoleId", attachment.document_id AS "DocumentId",
                   attachment.asserted_siren AS "Siren", document.source AS "Source", document.external_id AS "DocumentKey",
                   document.url AS "Url", attachment.record_url AS "RecordUrl", attachment.locator AS "Locator"
            FROM ingestion.biography_attachment attachment
            JOIN ingestion.document document ON document.id = attachment.document_id
            WHERE attachment.asserted_siren IS NOT NULL AND (@role::bigint IS NULL OR attachment.role_observation_id = @role)
            """, new { role }, tx, commandTimeout: 120, cancellationToken: token));
        var origins = records.Where(piece => BusinessNumbers.IsSiren(piece.Siren))
            .Select(piece => (Piece: piece, Origin: Adapters.GetValueOrDefault(piece.Source)?.Invoke(piece)))
            .Where(item => item.Origin is not null).ToArray();
        if (origins.Length == 0)
            return;

        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.biography_identifier_origin(role_observation_id, document_id, original_authority, original_reference, is_original)
            SELECT * FROM unnest(@roles, @documents, @authorities, @references, @originals)
            ON CONFLICT (role_observation_id, document_id) DO NOTHING
            """, new
        {
            roles = origins.Select(item => item.Piece.RoleId).ToArray(),
            documents = origins.Select(item => item.Piece.DocumentId).ToArray(),
            authorities = origins.Select(item => item.Origin!.Authority).ToArray(),
            references = origins.Select(item => item.Origin!.Reference).ToArray(),
            originals = origins.Select(item => item.Origin!.IsOriginal).ToArray()
        }, tx, commandTimeout: 120, cancellationToken: token));
    }
}
