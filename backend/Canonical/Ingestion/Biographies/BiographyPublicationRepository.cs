using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal static class BiographyPublicationRepository
{
    // Start just before this collection, even when the edition itself has
    // already published independent exercises or some of its corrections.
    // Every replay must compare the same episodes, regardless of delivery.
    internal static async Task<PriorPosition[]> PriorPositionsAsync(NpgsqlConnection db, string source, string personKey,
        string holder, DocumentApproval current, CancellationToken token) =>
        (await db.QueryAsync<PriorPosition>(new CommandDefinition("""
            WITH latest AS (
                SELECT b.id FROM ingestion.batch b
                JOIN ingestion.document collection ON collection.id = b.document_id
                JOIN ingestion.available_document_reading current ON current.id = @DocumentId
                WHERE b.source = @source AND b.publication_scope = ''
                  AND collection.sha256 <> current.analysis_input->>'ArchiveSha256'
                ORDER BY b.revision DESC LIMIT 1
            )
            SELECT original.id AS ObservationId, original.external_id AS RoleKey, p.title, org.display_name AS Organization,
                   p.effective_from_raw AS "Start", p.effective_to_raw AS "End",
                   d.id AS DocumentId, d.sha256, reading.input_sha256 AS InputSha256
            FROM latest
            JOIN ingestion.position_observation p ON p.batch_id = latest.id AND p.person_key = @personKey
            JOIN ingestion.public_observation visible ON visible.id = p.observation_id
            LEFT JOIN ingestion.position_history h ON h.observation_id = p.observation_id
            JOIN ingestion.public_observation original ON original.id = coalesce(h.origin_id, p.observation_id)
            JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (original.batch_id, p.person_key)
            JOIN ingestion.organization_observation org ON (org.batch_id, org.source_entity_id) = (original.batch_id, p.organization_key)
            JOIN ingestion.observation_document l ON l.observation_id = original.id
            JOIN ingestion.document d ON d.id = l.document_id AND d.source = @source
            LEFT JOIN ingestion.available_document_reading reading ON reading.id = d.id
            WHERE (name.given_name || ' ' || name.family_name) = @holder
              AND d.sha256 <> @Sha256 AND p.temporal_status <> 'planned' AND NOT p.temporal_conflict
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = name.observation_id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = org.observation_id)
            ORDER BY p.effective_from, p.effective_to, original.external_id COLLATE "C"
            """, new { source, personKey, holder, current.DocumentId, current.Sha256 }, cancellationToken: token))).ToArray();

    internal sealed record AppliedCorrection(long DocumentId, long RelationId, long PriorId, long ReplacementId,
        string PersonKey, string Correction);

    internal static async Task<AppliedCorrection[]> AppliedCorrectionsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        long[] documents, CancellationToken token) =>
        (await db.QueryAsync<AppliedCorrection>(new CommandDefinition("""
            SELECT DISTINCT review.document_id AS "DocumentId", v.relation_id AS "RelationId",
                review.obsolete_observation_id AS "PriorId", v.observation_id AS "ReplacementId",
                role.person_key AS "PersonKey", review.correction::text AS "Correction"
            FROM knowledge.position_correction_review review
            JOIN ingestion.active_position_revision v ON v.relation_id = review.position_relation_id
            JOIN ingestion.position_observation role ON role.observation_id = v.observation_id
            WHERE review.document_id = ANY(@documents) AND review.state = 'confirmed'
            ORDER BY "ReplacementId"
            """, new { documents }, tx, cancellationToken: token))).ToArray();

    internal static Task<(Guid? Batch, long Revision)> ReadLatestBatchAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<(Guid? Batch, long Revision)>(new CommandDefinition("""
            SELECT id, revision FROM ingestion.batch WHERE source = @source AND publication_scope = ''
            ORDER BY revision DESC LIMIT 1
            """, new { source }, tx, cancellationToken: token));

    internal static async Task<BiographyFact[]> PreviousFactsAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, Guid? batch, string[] people, CancellationToken token)
    {
        var rows = await db.QueryAsync<BiographyFact>(new CommandDefinition("""
            SELECT p.person_key AS PersonKey, p.organization_key AS OrganizationKey, proof.external_id AS RoleKey, proof.id AS PriorObservationId, b.id AS BatchId,
                coalesce(h.origin_id, proof.id) AS OriginId,
                EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = proof.id) AND
                (h.origin_id IS NULL OR EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = h.origin_id)) AND
                EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = person.id) AND
                EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = org.id) AS WasPublic,
                holder.given_name AS GivenName, holder.family_name AS FamilyName, p.title, employer.display_name AS Organization,
                employer.sector, employer.original_type AS OrganizationType, p.position_kind AS Kind, p.temporal_status AS PriorTemporalStatus,
                to_char(p.effective_from, CASE p.effective_from_precision WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS Start,
                to_char(p.effective_to, CASE p.effective_to_precision WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS End,
                proof.observed_on::text AS Observed, p.source_published_on::text AS Published,
                proof.locator, person.locator AS PersonLocator, org.locator AS OrganizationLocator,
                d.url, d.sha256, d.id AS DocumentId,
                org_link.document_id AS OrganizationDocumentId,
                ARRAY(SELECT DISTINCT k.external_id FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = org.id AND scope = 'document')
                    AS OrganizationDocumentAliases,
                attestation.fingerprint AS PriorAttestationDigest,
                ARRAY(SELECT DISTINCT k.external_id FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = proof.id AND scope = 'observation') AS RoleAliases,
                ARRAY(SELECT DISTINCT k.external_id FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = person.id AND scope = 'observation') AS PersonAliases,
                ARRAY(SELECT DISTINCT k.external_id FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = org.id AND scope = 'observation') AS OrganizationAliases,
                ARRAY(SELECT DISTINCT unnest(ARRAY[d.url, d.external_id] || d.withdrawal_aliases || ARRAY(
                    SELECT k.external_id FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = proof.id AND scope = 'document'))) AS DocumentAliases,
                approved.reading_attempt AS ReadingAttempt, approved.review_attempt AS ReviewAttempt,
                coalesce(approved.approved_passages, '{}') AS ApprovedPassages
            FROM ingestion.position_observation p
            JOIN ingestion.observation proof ON proof.id = p.observation_id
            LEFT JOIN ingestion.position_history h ON h.observation_id = proof.id
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (coalesce(h.origin_batch, p.batch_id), p.person_key)
            JOIN ingestion.observation person ON person.id = holder.observation_id
            JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (coalesce(h.origin_batch, p.batch_id), p.organization_key)
            JOIN ingestion.observation org ON org.id = employer.observation_id
            LEFT JOIN ingestion.observation_document org_link ON org_link.observation_id = org.id
            JOIN ingestion.batch b ON b.id = p.batch_id
            LEFT JOIN ingestion.observation_document link ON link.observation_id = proof.id
            JOIN ingestion.document d ON d.id = coalesce(link.document_id, b.document_id)
            LEFT JOIN ingestion.biography_approval approved ON approved.observation_id = proof.id
            LEFT JOIN ingestion.biography_organization_attestation attestation ON attestation.role_observation_id = proof.id
            WHERE b.source = @source AND b.publication_scope = '' AND (b.id = @batch OR p.person_key = ANY(@people)
                OR EXISTS (SELECT FROM unnest(@people) key WHERE starts_with(p.person_key, key || ':holder:')))
            ORDER BY b.revision DESC, proof.id
            """, new { source, batch, people }, tx, cancellationToken: token));
        return rows.ToArray();
    }

    internal static async Task SaveEvidenceAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid accepted, BiographyFact[] rows,
        Dictionary<string, long> links, CancellationToken token)
    {
        // Older accepted editions and manifest mappings already carry their own
        // document key. Preserve it when no new reading replaced that evidence.
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.observation_document (observation_id, document_id)
            SELECT o.id, p.document_id FROM unnest(@keys, @documents) p(key, document_id)
            JOIN ingestion.observation o ON o.batch_id = @accepted AND o.external_id = p.key
            ON CONFLICT DO NOTHING
            """, new { accepted, keys = links.Keys.ToArray(), documents = links.Values.ToArray() }, tx, cancellationToken: token));
        foreach (var role in rows.Where(r => r.ReadingAttempt is not null && r.ReviewAttempt is not null))
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.biography_approval(observation_id, reading_attempt, review_attempt, approved_passages)
                SELECT id, @ReadingAttempt, @ReviewAttempt, @ApprovedPassages FROM ingestion.observation
                WHERE batch_id = @accepted AND external_id = @RoleKey ON CONFLICT DO NOTHING
                """, new { accepted, role.ReadingAttempt, role.ReviewAttempt, role.ApprovedPassages, role.RoleKey }, tx, cancellationToken: token));
        foreach (var role in rows)
            await SaveAttachmentsAsync(db, tx, accepted, role, token);
    }

    private static async Task SaveAttachmentsAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid accepted, BiographyFact fact,
        CancellationToken token)
    {
        var role = await db.ExecuteScalarAsync<long?>(new CommandDefinition("""
            SELECT id FROM ingestion.position_observation p JOIN ingestion.observation o ON o.id = p.observation_id
            WHERE o.batch_id = @accepted AND o.external_id = @RoleKey
            """, new { accepted, fact.RoleKey }, tx, cancellationToken: token));
        if (role is null)
            return;
        if (fact.Attestation is null)
        {
            if (fact.PriorObservationId is { } prior)
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.biography_organization_attestation (role_observation_id, siren, required_documents, fingerprint)
                    SELECT @role, siren, required_documents, fingerprint
                    FROM ingestion.biography_organization_attestation WHERE role_observation_id = @prior;
                    INSERT INTO ingestion.biography_attachment (role_observation_id, document_id, support_kind, asserted_siren,
                        locator, nature, record_url, observed_organization_on, verified_facts, withdrawal_sources, record_wide_withdrawal,
                        reading_document_id, reading_attempt_id, reading_input_sha256, reading_facts_sha256)
                    SELECT @role, document_id, support_kind, asserted_siren, locator, nature, record_url, observed_organization_on,
                        verified_facts, withdrawal_sources, record_wide_withdrawal,
                        reading_document_id, reading_attempt_id, reading_input_sha256, reading_facts_sha256
                    FROM ingestion.biography_attachment WHERE role_observation_id = @prior;
                    INSERT INTO ingestion.biography_identifier_origin (role_observation_id, document_id,
                        original_authority, original_reference, is_original)
                    SELECT @role, document_id, original_authority, original_reference, is_original
                    FROM ingestion.biography_identifier_origin WHERE role_observation_id = @prior
                    """, new { role, prior }, tx, cancellationToken: token));
            return;
        }
        var attestation = fact.Attestation;
        var fingerprint = BiographyPublication.AttestationDigest(attestation);
        if (fingerprint is null)
            return;
        var documents = new long[attestation.Sources.Length];
        for (var i = 0; i < documents.Length; i++)
            documents[i] = await SaveSupportDocumentAsync(db, tx, attestation.Sources[i], token);
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.biography_organization_attestation (role_observation_id, siren, required_documents, fingerprint)
            VALUES (@role, @Siren, @required, @fingerprint)
            """, new { role, attestation.Siren, required = documents.Order().ToArray(), fingerprint }, tx, cancellationToken: token));
        for (var i = 0; i < documents.Length; i++)
        {
            var proof = attestation.Sources[i];
            var support = proof.Support!;
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.biography_attachment (role_observation_id, document_id, support_kind, asserted_siren, locator,
                    nature, record_url, observed_organization_on, verified_facts, withdrawal_sources, record_wide_withdrawal,
                    reading_document_id, reading_attempt_id, reading_input_sha256, reading_facts_sha256)
                VALUES (@role, @documentId, @kind, @AssertedSiren, @Locator, @Nature, @RecordUrl, @observed, @VerifiedFactsJson::jsonb,
                    @withdrawalSources, @RecordWideWithdrawal, @readingDocument, @readingAttempt, @readingInput, @readingFacts)
                """, new
            {
                role,
                documentId = documents[i],
                kind = (int)support.Kind,
                support.AssertedSiren,
                proof.Locator,
                proof.Nature,
                proof.RecordUrl,
                observed = Day(proof.ObservedOrganizationOn)?.ToDateTime(TimeOnly.MinValue),
                proof.VerifiedFactsJson,
                withdrawalSources = support.WithdrawalSources.Append(support.Source).Distinct(StringComparer.Ordinal).ToArray(),
                support.RecordWideWithdrawal,
                readingDocument = support.Reading?.DocumentId,
                readingAttempt = support.Reading?.AttemptId,
                readingInput = support.Reading?.InputSha256,
                readingFacts = support.Reading?.FactsSha256
            }, tx, cancellationToken: token));
        }
        await BiographyIdentifierOrigins.RestoreAsync(db, tx, role, token);
    }

    private static async Task<long> SaveSupportDocumentAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        BiographyOrganizationEvidence proof, CancellationToken token)
    {
        var source = proof.Support!.Source;
        var document = proof.Document;
        await db.ExecuteAsync(new CommandDefinition("INSERT INTO ingestion.source(key) VALUES (@source) ON CONFLICT DO NOTHING",
            new { source }, tx, cancellationToken: token));
        var publicKey = source + ":" + Digest(document.ExternalId)[..24] + ":" + document.Sha256;
        return await BiographyCaptureRepository.InsertDocumentAsync(db, tx, source, document.ExternalId, document,
            "biography-attestation:" + document.Sha256,
            new[] { document.Id, document.ExternalId, document.Url, document.Sha256, publicKey, proof.RecordUrl }
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray(), null, token,
            publicKey: publicKey);
    }
}
