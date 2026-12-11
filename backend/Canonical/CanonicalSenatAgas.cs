using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record CollectedSenatAgas(ObservationSnapshot Snapshot, SenatAgasSnapshot Details);

internal sealed class CanonicalSenatAgas(SenatAgasConnector connector)
{
    public async Task<CollectedSenatAgas> CollectAsync(CancellationToken token)
    {
        var details = await connector.ReadAsync(token);
        var edition = details.Edition.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var document = new ObservationDocument(DocumentId(details), edition, "Sénat",
            "Liste des collaborateurs par sénateur (AGAS)", SenatAgasConnector.PdfUrl,
            "Réutilisation publique à vérifier", details.AcquiredAt, details.Edition, details.PdfSha256);
        var snapshot = new ObservationSnapshot(SenatAgasConnector.Source, document, [], details.Rows.Count, 0,
            new Dictionary<string, int>());
        return new CollectedSenatAgas(snapshot, details);
    }

    // SnapshotStore holds the Senate source lock before the AGAS source lock for this transaction.
    private static Task<SenateReference?> FindCurrentReferenceAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, SenatAgasSnapshot snapshot, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<SenateReference>(new CommandDefinition(
            """
            SELECT batch.id AS BatchId, batch.revision, document.id AS DocumentId
            FROM ingestion.source AS active
            JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (active.key, active.revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE active.key = 'senat' AND document.url = @url AND document.sha256 = @SenateExportSha256
              AND NOT EXISTS (
                SELECT FROM ingestion.withdrawal AS withdrawal
                WHERE (withdrawal.source, withdrawal.scope, withdrawal.external_id) = ('senat', 'document', document.external_id)
              )
            """, new { url = SenatConnector.ExportUrl, snapshot.SenateExportSha256 }, transaction, cancellationToken: token));

    internal static async Task<bool> HasCurrentReferenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SenatAgasSnapshot snapshot, CancellationToken token) =>
        await FindCurrentReferenceAsync(connection, transaction, snapshot, token) is not null;

    internal static async Task<int> PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid batchId, SenatAgasSnapshot snapshot, CancellationToken token)
    {
        var reference = await FindCurrentReferenceAsync(connection, transaction, snapshot, token);
        if (reference is null)
            throw new InvalidDataException("L’export SQL de référence de l’AGAS n’est pas l’archive active et projetée du Sénat.");

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.senat_agas_edition (batch_id, pages, alphabetical_url, alphabetical_sha256,
                directory_url, directory_sha256, senate_batch_id, senate_export_sha256)
            VALUES (@batchId, @Pages, @alphabeticalUrl, @AlphabeticalSha256,
                @directoryUrl, @DirectorySha256, @senateBatchId, @SenateExportSha256)
            """, new { batchId, snapshot.Pages, alphabeticalUrl = SenatAgasConnector.AlphabeticalPdfUrl,
                snapshot.AlphabeticalSha256, directoryUrl = SenatAgasConnector.DirectoryUrl, snapshot.DirectorySha256,
                senateBatchId = reference.BatchId, snapshot.SenateExportSha256 }, transaction, cancellationToken: token));

        var documentId = DocumentId(snapshot);
        var input = JsonSerializer.Serialize(snapshot.Rows
            .Where(row => row.EmployerCandidate?.MandateLocators.Count == 1)
            .Select(row => Candidate(documentId, row, row.EmployerCandidate!)));
        var count = await connection.QuerySingleAsync<int>(new CommandDefinition(PersistCandidates,
            new { batchId, input, snapshot.Edition, senateBatchId = reference.BatchId,
                senateDocumentId = reference.DocumentId, senateRevision = reference.Revision }, transaction, cancellationToken: token));

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
            VALUES (@batchId, 'senat_agas_candidate', @count), (@batchId, 'senat_agas_unresolved', @unresolved);

            UPDATE ingestion.senat_agas_candidate SET display_name = NULL
            WHERE batch_id <> @batchId AND display_name IS NOT NULL;
            """, new { batchId, count, unresolved = snapshot.Rows.Count - count }, transaction, cancellationToken: token));

        await WithdrawAsync(connection, transaction, null, null, token);
        return count;
    }

    internal static Task WithdrawAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string? scope, string? key, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition(
            RedactWithdrawnNames, new { scope, key }, transaction, cancellationToken: token));

    private static CandidateInput Candidate(string documentId, SenatAgasRow row, SenatAgasEmployerCandidate employer)
    {
        var name = row.CollaboratorDisplayName[(row.CollaboratorDisplayName.IndexOf(' ') + 1)..];
        var withdrawalName = name.Replace('’', '\'').Normalize(NormalizationForm.FormC).ToUpperInvariant();
        return new CandidateInput(
            $"{SenatAgasConnector.Source}:collaboration:{CollaborationHash(documentId, row.Locator)}",
            $"{SenatAgasConnector.Source}:collaboration-withdrawal:{CollaborationHash(employer.SenatId, withdrawalName)}",
            employer.SenatId, name, row.Locator, employer.DirectoryLocator, employer.ActorLocator, employer.MandateLocators[0]);
    }

    private static string DocumentId(SenatAgasSnapshot snapshot)
    {
        // Keep the exact occurrence IDs from the earlier AGAS import.
        var hashes = Encoding.ASCII.GetBytes(snapshot.PdfSha256 + snapshot.AlphabeticalSha256 +
            snapshot.DirectorySha256 + snapshot.SenateExportSha256 + ":mandates-v2");
        return $"{SenatAgasConnector.Source}:v2:{Convert.ToHexStringLower(SHA256.HashData(hashes))}";
    }

    private static string CollaborationHash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    private sealed record SenateReference(Guid BatchId, long Revision, long DocumentId);

    private sealed record CandidateInput(string OccurrenceId, string WithdrawalKey, string SenatorMatricule, string DisplayName,
        string PdfLocator, string DirectoryLocator, string ActorLocator, string MandateLocator);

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
                AND mandate.effective_from <= @Edition AND (mandate.effective_to IS NULL OR mandate.effective_to >= @Edition)
            JOIN ingestion.public_observation AS actor_proof ON actor_proof.id = actor.observation_id
                AND actor_proof.batch_id = @senateBatchId AND actor_proof.locator = input."ActorLocator"
            JOIN ingestion.public_observation AS mandate_proof ON mandate_proof.id = elected.observation_id
                AND mandate_proof.locator = input."MandateLocator"
            JOIN ingestion.public_observation AS chamber_proof ON chamber_proof.id = chamber.observation_id
                AND chamber_proof.batch_id = @senateBatchId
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

    // A row ID fixes its reference edition. A stable key uses the latest edition already known at
    // withdrawal, or the first matching edition if the request preceded collection.
    private const string RedactWithdrawnNames = """
        WITH requests AS (
            SELECT external_id, scope, recorded_at FROM ingestion.withdrawal
            WHERE source = 'senat-agas' AND (@scope IS NULL OR scope = @scope) AND (@key IS NULL OR external_id = @key)
        ), targets AS (
            SELECT target.batch_id, target.senator_matricule, target.withdrawal_key
            FROM requests AS request
            CROSS JOIN LATERAL (
                SELECT candidate.batch_id, candidate.senator_matricule, candidate.withdrawal_key
                FROM ingestion.senat_agas_candidate AS candidate
                JOIN ingestion.batch AS edition ON edition.id = candidate.batch_id
                WHERE request.scope = 'observation' AND request.external_id IN (candidate.occurrence_id, candidate.withdrawal_key)
                ORDER BY (edition.accepted_at <= request.recorded_at) DESC,
                         CASE WHEN edition.accepted_at <= request.recorded_at THEN edition.revision END DESC,
                         edition.revision
                LIMIT 1
            ) AS target
        )
        UPDATE ingestion.senat_agas_candidate AS candidate SET display_name = NULL
        FROM ingestion.batch AS batch
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE candidate.batch_id = batch.id AND candidate.display_name IS NOT NULL AND (
            EXISTS (SELECT FROM requests WHERE scope = 'document' AND external_id = document.external_id)
            OR EXISTS (
                SELECT FROM targets AS target
                WHERE target.senator_matricule = candidate.senator_matricule
                  AND (target.withdrawal_key = candidate.withdrawal_key OR NOT EXISTS (
                    SELECT FROM ingestion.senat_agas_candidate AS known
                    WHERE known.batch_id = target.batch_id AND known.senator_matricule = target.senator_matricule
                      AND known.withdrawal_key = candidate.withdrawal_key
                  ))
            )
        )
        """;
}
