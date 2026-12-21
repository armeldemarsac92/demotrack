using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// Validate the immutable capture against the live grant again at file upload and batch creation.
internal sealed record BatchDocument(long Id, string ExternalId, string Sha256, string InputSha256, string Input)
{
    internal static async Task<HashSet<long>> AllowedAsync(NpgsqlConnection db, string source, long[] ids,
        Func<BatchDocument, bool> permitted, CancellationToken token, bool currentEdition = false)
    {
        var documents = await db.QueryAsync<BatchDocument>(new CommandDefinition("""
            SELECT d.id, doc.external_id AS "ExternalId", d.sha256, d.input_sha256 AS "InputSha256", d.analysis_input::text AS "Input"
            FROM ingestion.available_document_reading d JOIN ingestion.document doc USING (id)
            WHERE d.id = ANY(@ids) AND d.source = @source
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
              AND (NOT @currentEdition OR EXISTS (
                  SELECT FROM knowledge.source_projection current
                  JOIN ingestion.batch b ON (b.source, b.revision) = (current.source, current.revision)
                  JOIN ingestion.document origin ON origin.id = b.document_id AND origin.sha256 = d.sha256
                  WHERE current.source = d.source
                    AND NOT EXISTS (SELECT FROM knowledge.superseded_edition n WHERE n.source = d.source)
                    AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = origin.id)))
            """, new { source, ids, currentEdition }, cancellationToken: token));
        return documents.Where(permitted).Select(d => d.Id).ToHashSet();
    }

    internal bool Permits(DocumentTransfer? grant)
    {
        if (grant is not { Online: true })
            return false;
        var capture = JsonElement.Parse(Input);
        return capture.TryGetProperty("Authorization", out var reference) && reference.GetString() == grant.Reference &&
            capture.TryGetProperty("Destination", out var destination) && destination.GetString() == grant.Destination;
    }

    public override string ToString() => $"{nameof(BatchDocument)} {{ Id = {Id} }}";
}
