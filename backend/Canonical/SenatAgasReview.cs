using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class SenatAgasReview
{
    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, SenatAgasSnapshot snapshot,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object parameters) => new(sql, parameters, transaction, cancellationToken: token);

        // Always lock the reference first. A concurrent renewal must never mix two exports.
        var senateRevision = await SnapshotStore.LockSourceAsync(connection, transaction, SenatConnector.Source, token);
        var reference = await connection.QuerySingleOrDefaultAsync<(Guid BatchId, long DocumentId)>(Command("""
            SELECT batch.id, document.id
            FROM ingestion.batch AS batch
            JOIN knowledge.source_projection AS projected USING (source, revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE batch.source = 'senat' AND batch.revision = @senateRevision AND batch.publication_scope = ''
              AND document.url = @url AND document.sha256 = @SenateExportSha256
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
            """, new { senateRevision, url = SenatConnector.ExportUrl, snapshot.SenateExportSha256 }));
        if (reference == default)
            return new SnapshotResult(null, 0, "waiting", 0);

        var edition = snapshot.Edition.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var document = new ObservationDocument(snapshot.DocumentId, edition, "Sénat",
            "Liste des collaborateurs par sénateur (AGAS)", SenatAgasConnector.PdfUrl,
            "Réutilisation publique à vérifier", snapshot.AcquiredAt, snapshot.Edition, snapshot.PdfSha256);
        var review = new ObservationSnapshot(SenatAgasConnector.Source, document, [], snapshot.Rows.Count, 0,
            new Dictionary<string, int>())
        { ReviewOnly = true };
        var result = await SnapshotStore.AcceptAsync(connection, transaction, review, "", null, token);
        if (result.Outcome != "accepted")
            return result;

        var batchId = result.BatchId!.Value;
        var senateBatchId = reference.BatchId;
        await connection.ExecuteAsync(Command("""
            INSERT INTO ingestion.senat_agas_edition (batch_id, pages, alphabetical_url, alphabetical_sha256,
                directory_url, directory_sha256, senate_batch_id, senate_export_sha256)
            VALUES (@batchId, @Pages, @alphabeticalUrl, @AlphabeticalSha256,
                @directoryUrl, @DirectorySha256, @senateBatchId, @SenateExportSha256)
            """, new
        {
            batchId,
            snapshot.Pages,
            alphabeticalUrl = SenatAgasConnector.AlphabeticalPdfUrl,
            snapshot.AlphabeticalSha256,
            directoryUrl = SenatAgasConnector.DirectoryUrl,
            snapshot.DirectorySha256,
            senateBatchId,
            snapshot.SenateExportSha256
        }));

        var input = JsonSerializer.Serialize(snapshot.Rows
            .Where(row => row.EmployerCandidate?.MandateLocators.Count == 1)
            .Select(row =>
            {
                var employer = row.EmployerCandidate!;
                var mention = SenatAgasSnapshot.Mention(document.ExternalId, row);
                return new
                {
                    OccurrenceId = mention.Id,
                    mention.WithdrawalKey,
                    SenatorMatricule = employer.SenatId,
                    DisplayName = mention.Name,
                    PdfLocator = row.Locator,
                    employer.DirectoryLocator,
                    employer.ActorLocator,
                    MandateLocator = employer.MandateLocators[0]
                };
            }));
        var count = await connection.QuerySingleAsync<int>(Command(PersistCandidates,
            new { batchId, input, edition, senateBatchId, senateDocumentId = reference.DocumentId, senateRevision }));
        await connection.ExecuteAsync(Command("""
            INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
            VALUES (@batchId, 'senat_agas_candidate', @count), (@batchId, 'senat_agas_unresolved', @unresolved);

            UPDATE ingestion.senat_agas_candidate SET display_name = NULL
            WHERE batch_id <> @batchId AND display_name IS NOT NULL;
            """, new { batchId, count, unresolved = snapshot.Rows.Count - count }));
        await transaction.CommitAsync(token);
        return result with { Observations = count };
    }

    private const string PersistCandidates = """
        WITH matched AS (
            SELECT input.*, actor.observation_id AS actor_id, elected.observation_id AS mandate_id,
                   chamber.observation_id AS chamber_id,
                   count(*) OVER (PARTITION BY input."OccurrenceId") AS matches
            FROM jsonb_to_recordset(CAST(@input AS jsonb)) AS input(
                "OccurrenceId" text, "WithdrawalKey" text, "SenatorMatricule" text, "DisplayName" text,
                "PdfLocator" text, "DirectoryLocator" text, "ActorLocator" text, "MandateLocator" text)
            JOIN read_model.projected_identity AS actor ON actor.source_entity_id = 'senat:person:' || input."SenatorMatricule"
                AND actor.kind = 'person' AND (actor.source, actor.revision, actor.document_id) = ('senat', @senateRevision, @senateDocumentId)
            JOIN read_model.projected_identity AS chamber ON chamber.source_entity_id = 'senat:org:senat'
                AND chamber.kind = 'organization' AND (chamber.source, chamber.revision, chamber.document_id) = ('senat', @senateRevision, @senateDocumentId)
            JOIN read_model.projected_position AS elected ON (elected.person_id, elected.organization_id) = (actor.entity_id, chamber.entity_id)
                AND (elected.source, elected.revision, elected.document_id) = ('senat', @senateRevision, @senateDocumentId)
            JOIN ingestion.position_observation AS mandate ON mandate.observation_id = elected.observation_id
                AND mandate.batch_id = @senateBatchId AND mandate.position_kind = 'parliamentary_mandate'
                AND NOT coalesce(mandate.temporal_conflict, false) AND mandate.effective_from <= CAST(@edition AS date)
                AND (mandate.effective_to IS NULL OR mandate.effective_to >= CAST(@edition AS date))
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.public_observation
                WHERE id = actor.observation_id AND batch_id = @senateBatchId AND locator = input."ActorLocator" LIMIT 1
            ) AS actor_proof
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.public_observation
                WHERE id = elected.observation_id AND locator = input."MandateLocator" LIMIT 1
            ) AS mandate_proof
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.public_observation
                WHERE id = chamber.observation_id AND batch_id = @senateBatchId LIMIT 1
            ) AS chamber_proof
        ), inserted AS (
            INSERT INTO ingestion.senat_agas_candidate (occurrence_id, batch_id, withdrawal_key, senator_matricule,
                display_name, pdf_locator, directory_locator, actor_locator, mandate_locator,
                actor_observation_id, mandate_observation_id, chamber_observation_id)
            SELECT "OccurrenceId", @batchId, "WithdrawalKey", "SenatorMatricule", "DisplayName", "PdfLocator",
                "DirectoryLocator", "ActorLocator", "MandateLocator", actor_id, mandate_id, chamber_id
            FROM matched WHERE matches = 1
            RETURNING 1
        )
        SELECT count(*)::integer FROM inserted
        """;
}
