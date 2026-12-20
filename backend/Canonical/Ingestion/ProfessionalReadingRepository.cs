using Dapper;
using Npgsql;
using static Demotrack.Canonical.Ingestion.ProfessionalPublication;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ProfessionalReadingRepository(NpgsqlConnection db, NpgsqlTransaction? tx = null)
{
    internal sealed record DecisionAnswer(Guid Attempt, string Facts, string Response);
    internal sealed record ReadingAnswer(Guid Attempt, string Facts, string Raw, string RawResponse, string NormalizedResponse);
    internal sealed record LegalCapture(long DocumentId, string Sha256, string InputSha256, string Json, string Url, string CollectedAt);
    internal sealed record ProfileMetadata(string Url, string CollectedAt);

    internal async Task<ProfessionalAffiliationSearch.Lead?> LeadAsync(Stored profile, CancellationToken token)
    {
        var leads = (await db.QueryAsync<ProfessionalAffiliationSearch.Lead>(new CommandDefinition("""
            SELECT DISTINCT request_key AS "RequestKey", siren AS "Siren", employer_name AS "EmployerName",
                usage_name AS "UsageName", website_origin AS "WebsiteOrigin", given_name AS "GivenName", family_name AS "FamilyName",
                after_on::timestamp AS "AfterOn"
            FROM knowledge.professional_publication_lead WHERE ('document:' || request_key) = ANY(@Aliases)
            LIMIT 2
            """, new { profile.Aliases }, tx, cancellationToken: token))).ToArray();
        return leads is [var lead] ? lead : null;
    }

    internal Task<ProfileMetadata?> ProfileAsync(string source, DocumentApproval profileApproval, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<ProfileMetadata>(new CommandDefinition("""
            SELECT base.url AS "Url", base.collected_at::text AS "CollectedAt"
            FROM ingestion.available_document_reading d
            JOIN ingestion.document base ON base.id = d.id
            WHERE (d.id,d.sha256,d.input_sha256) = (@DocumentId,@Sha256,@InputSha256) AND d.source = @source
            """, new { profileApproval.DocumentId, profileApproval.Sha256, profileApproval.InputSha256, source }, tx, cancellationToken: token));

    internal async Task<LegalCapture?> PublisherAsync(string source, ProfessionalAffiliationSearch.Lead lead,
        Stored profile, PublisherEdition edition, string reference, CancellationToken token)
    {
        var matches = (await db.QueryAsync<LegalCapture>(new CommandDefinition("""
            SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256", d.analysis_input::text AS "Json",
                base.url AS "Url", base.collected_at::text AS "CollectedAt"
            FROM ingestion.available_document_reading d
            JOIN ingestion.document base ON base.id = d.id
            WHERE d.source = @source AND (base.external_id,base.url,d.sha256) = (@ExternalId,@Url,@Sha256)
                AND d.analysis_input->'PublisherIdentity' = 'true'::jsonb
                AND d.analysis_input->'Aliases' ? ('document:' || @RequestKey)
                AND ('document:' || base.url) = ANY(@Aliases)
                AND d.analysis_input ->> 'Destination' = @Destination
                AND d.analysis_input ->> 'Authorization' = @reference
            LIMIT 2 FOR SHARE OF base
            """, new { source, edition.ExternalId, edition.Url, edition.Sha256, lead.RequestKey, profile.Aliases, profile.Destination, reference }, tx, cancellationToken: token))).ToArray();
        return matches is [var capture] ? capture : null;
    }

    internal Task<ReadingAnswer?> AnswerAsync(DocumentApproval approval, string request, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<ReadingAnswer>(new CommandDefinition("""
            SELECT n.attempt_id AS "Attempt", n.facts::text AS "Facts", raw.anchored_facts::text AS "Raw",
                raw_attempt.response_json AS "RawResponse", normalized_attempt.response_json AS "NormalizedResponse"
            FROM knowledge.document_normalized_facts n
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
            JOIN knowledge.document_analysis_attempt raw_attempt ON raw_attempt.id = raw.id
            JOIN knowledge.document_analysis_attempt normalized_attempt ON normalized_attempt.id = n.attempt_id
            JOIN knowledge.document_analysis_binding b ON (b.input_document_id, b.request_key, b.attempt_id) =
                (n.document_id, n.request_key, n.attempt_id)
            JOIN ingestion.available_document_reading live ON (live.id,live.sha256,live.input_sha256) =
                (n.document_id,n.sha256,n.input_sha256)
            WHERE (n.document_id,n.sha256,n.input_sha256,n.request_key) = (@DocumentId,@Sha256,@InputSha256,@request)
                AND b.withdrawn_at IS NULL AND b.reconciliation IS NOT NULL
                AND raw_attempt.status = 'response_received' AND normalized_attempt.status = 'response_received'
                AND raw_attempt.payload_redacted_at IS NULL AND normalized_attempt.payload_redacted_at IS NULL
            FOR SHARE OF b,raw_attempt,normalized_attempt
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, request }, tx, cancellationToken: token));

    internal Task<DecisionAnswer?> DecisionAsync(DocumentApproval approval, string request, string nature, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<DecisionAnswer>(new CommandDefinition("""
            SELECT a.id AS "Attempt", a.anchored_facts::text AS "Facts", a.response_json AS "Response"
            FROM knowledge.document_analysis_binding b JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
            WHERE (b.input_document_id,b.request_key,d.sha256,d.input_sha256) = (@DocumentId,@request,@Sha256,@InputSha256)
                AND b.withdrawn_at IS NULL AND a.contract_version = @Contract AND a.model = @Model
                AND a.conversion_generation = @Generation AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
            """, new
        {
            approval.DocumentId,
            approval.Sha256,
            approval.InputSha256,
            request,
            DecisionReview.Contract,
            LunaResponses.Model,
            DecisionReview.Question(nature).Generation
        }, tx, cancellationToken: token));
}
