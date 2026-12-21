using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class DocumentaryReviewStaging
{
    private static readonly JsonSerializerOptions RecordsJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static async Task PersistAsync(ObservationSnapshot snapshot, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid batchId, CancellationToken token)
    {
        Task WriteAsync<T>(string sql, IEnumerable<T> records)
        {
            var rows = records.ToArray();
            return rows.Length == 0 ? Task.CompletedTask : connection.ExecuteAsync(new CommandDefinition(sql,
                new { batchId, rows = JsonSerializer.Serialize(rows, RecordsJson) }, transaction, cancellationToken: token));
        }

        await WriteAsync(AdministrativeDocument, snapshot.Observations.OfType<AdministrativeDocumentObservation>()
            .Select(document => new
            {
                document.Evidence.ExternalId,
                document.Origin,
                document.DocumentKind,
                document.CommunicatedAt,
                document.UpdatedAt,
                document.PublishedAt
            }));
        await WriteAsync(AdministrativeAssertion, snapshot.Observations.OfType<AdministrativeAssertionObservation>()
            .Select(assertion => new
            {
                assertion.Evidence.ExternalId,
                assertion.Role,
                assertion.Organization,
                assertion.GivenName,
                assertion.FamilyName,
                assertion.SourcePersonReference,
                assertion.Scope,
                assertion.StartsAt,
                assertion.EndsAt
            }));
        await WriteAsync(WikidataClaim, snapshot.Observations.OfType<WikidataClaimObservation>()
            .Select(claim => new
            {
                claim.Evidence.ExternalId,
                claim.Qid,
                claim.Property,
                claim.ValueQid,
                claim.Rank,
                claim.BiographyId,
                claim.BiographyUrl,
                claim.StartsAt,
                claim.EndsAt,
                claim.Degrees,
                claim.ClaimReferences
            }));
    }

    private const string AdministrativeDocument = """
        INSERT INTO ingestion.administrative_document_observation
            (observation_id, origin, document_kind, communicated_at, updated_at, published_at)
        SELECT proof.id, input.origin, input.document_kind, input.communicated_at, input.updated_at, input.published_at
        FROM jsonb_to_recordset(@rows::jsonb) AS input(
            external_id text, origin text, document_kind text, communicated_at text, updated_at text, published_at text)
        JOIN ingestion.observation AS proof ON (proof.batch_id, proof.external_id) = (@batchId, input.external_id)
        """;

    private const string AdministrativeAssertion = """
        INSERT INTO ingestion.administrative_assertion_observation (
            observation_id, role, organization, given_name, family_name, source_person_reference, scope, starts_at, ends_at)
        SELECT proof.id, input.role, input.organization, input.given_name, input.family_name,
               input.source_person_reference, input.scope, input.starts_at, input.ends_at
        FROM jsonb_to_recordset(@rows::jsonb) AS input(
            external_id text, role text, organization text, given_name text, family_name text,
            source_person_reference text, scope text, starts_at text, ends_at text)
        JOIN ingestion.observation AS proof ON (proof.batch_id, proof.external_id) = (@batchId, input.external_id)
        """;

    private const string WikidataClaim = """
        INSERT INTO ingestion.wikidata_claim_observation (
            observation_id, qid, property, value_qid, rank, biography_id, biography_url, starts_at, ends_at, degrees, claim_references)
        SELECT proof.id, input.qid, input.property, input.value_qid, input.rank, input.biography_id, input.biography_url,
               input.starts_at, input.ends_at, input.degrees, input.claim_references
        FROM jsonb_to_recordset(@rows::jsonb) AS input(
            external_id text, qid text, property text, value_qid text, rank text, biography_id text, biography_url text,
            starts_at jsonb, ends_at jsonb, degrees text[], claim_references jsonb)
        JOIN ingestion.observation AS proof ON (proof.batch_id, proof.external_id) = (@batchId, input.external_id)
        """;
}
