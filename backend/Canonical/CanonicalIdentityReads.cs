using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalIdentityReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/entities/{id:guid}");
        routes.MapGet("/identity", async (Guid id, CanonicalIdentityReads reads, CancellationToken token) =>
        {
            var rows = await reads.IdentityAsync(id, token);
            if (rows.Count == 0)
            {
                return Results.NotFound();
            }

            var anchors = rows.Where(row => row.AliasId == id).Select(row => row.CanonicalId).Distinct().Take(2).ToArray();
            return Results.Ok(new
            {
                id,
                canonicalId = anchors.Length == 1 ? anchors[0] : id,
                links = rows.Where(row => row.AliasId.HasValue).Select(row => new
                {
                    row.AliasId, row.ClaimEvidenceId, row.DecisionEvidenceId, row.ClaimLocator,
                    row.DecisionLocator, row.ReferenceId, row.RuleVersion, row.Method, row.ProviderEntityId,
                    evidenceBasis = row.Method switch
                    {
                        IdentityResolution.NominalDocument =>
                            row.ReferenceId is null ? "independent_appointment" : "document_reference",
                        IdentityResolution.NamedDocumentCitation => IdentityResolution.NamedDocumentCitation,
                        _ => null
                    },
                    row.CanonicalEvidenceId, row.CanonicalLocator, row.CanonicalDocumentId, row.CanonicalDocumentKey,
                    row.CanonicalSource, row.AliasEvidenceId, row.AliasLocator, row.AliasDocumentId,
                    row.AliasDocumentKey, row.AliasSource,
                    hatvpProof = row.HatvpProofJson is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : (JsonElement?)null,
                    documentaryProofs = row.DocumentaryProofsJson is { } pieces
                        ? JsonSerializer.Deserialize<JsonElement>(pieces) : (JsonElement?)null
                })
            });
        });

        routes.MapGet("/decisions", async (Guid id, long? after, int? limit,
            CanonicalIdentityReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var rows = await reads.DecisionsAsync(id, after ?? 0, size + 1, token);
            if (rows.Count == 0)
            {
                return Results.NotFound();
            }

            return Results.Ok(new
            {
                items = rows.Where(row => row.EvidenceId.HasValue).Take(size),
                next = rows.Count > size ? rows[size - 1].EvidenceId : null
            });
        }).CacheOutput(CanonicalOutputCache.Policy);
    }

    private const string EntityScope = """
        WITH entity_scope AS MATERIALIZED (
            SELECT @id::uuid AS requested_id, (
                SELECT read_model.identity_anchor(requested.entity_id)
                FROM read_model.identity AS requested
                WHERE requested.entity_id = @id
            ) AS canonical_id
        )
        """;

    private async Task<List<IdentityLinkRow>> IdentityAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        // The views expand several proof types. Compiling them dominates a lookup by one identity.
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: cancellationToken));
        var rows = (await connection.QueryAsync<IdentityLinkRow>(new CommandDefinition("""
            WITH pairs AS MATERIALIZED (
                SELECT canonical_id, alias_id FROM knowledge.identity_publication_link WHERE canonical_id = @id
                UNION
                SELECT canonical_id, alias_id FROM knowledge.identity_publication_link WHERE alias_id = @id
            ), public_links AS MATERIALIZED (
                SELECT proof.*
                FROM pairs
                CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(pairs.canonical_id, pairs.alias_id) AS proof
                WHERE read_model.identity_link_allows_publication(pairs.canonical_id, pairs.alias_id)
            )
            SELECT coalesce(proof.canonical_id, requested.entity_id) AS CanonicalId, proof.alias_id AS AliasId,
                   proof.claim_observation_id AS ClaimEvidenceId, proof.decision_observation_id AS DecisionEvidenceId,
                   CASE WHEN proof.claim_observation_id IS NOT NULL THEN proof.canonical_locator END AS ClaimLocator,
                   proof.decision_locator AS DecisionLocator,
                   proof.reference_id AS ReferenceId, proof.rule_version AS RuleVersion, proof.method AS Method,
                   proof.provider_entity_id AS ProviderEntityId,
                   proof.canonical_observation_id AS CanonicalEvidenceId, proof.canonical_locator AS CanonicalLocator,
                   proof.canonical_document_id AS CanonicalDocumentId, proof.canonical_document_key AS CanonicalDocumentKey,
                   proof.canonical_source AS CanonicalSource,
                   proof.alias_observation_id AS AliasEvidenceId, proof.alias_locator AS AliasLocator,
                   proof.alias_document_id AS AliasDocumentId, proof.alias_document_key AS AliasDocumentKey,
                   proof.alias_source AS AliasSource, proof.hatvp_proof_json AS HatvpProofJson,
                   proof.documentary_proofs_json AS DocumentaryProofsJson
            FROM read_model.identity AS requested
            LEFT JOIN LATERAL (
                SELECT link.*, canonical.locator AS canonical_locator, alias.locator AS alias_locator,
                       CASE WHEN link.decision_observation_id = alias.id THEN alias.locator ELSE act.locator END AS decision_locator,
                       canonical_doc.id AS canonical_document_id, canonical_doc.external_id AS canonical_document_key,
                       canonical_doc.source AS canonical_source,
                       alias_doc.id AS alias_document_id, alias_doc.external_id AS alias_document_key,
                       alias_doc.source AS alias_source, documentary.proof_json AS hatvp_proof_json,
                       NULL::text AS documentary_proofs_json
                FROM public_links AS link
                JOIN ingestion.observation AS canonical ON canonical.id = link.canonical_observation_id
                JOIN ingestion.batch AS canonical_batch ON canonical_batch.id = canonical.batch_id
                LEFT JOIN ingestion.observation_document AS canonical_piece ON canonical_piece.observation_id = canonical.id
                JOIN ingestion.document AS canonical_doc ON canonical_doc.id = coalesce(canonical_piece.document_id, canonical_batch.document_id)
                JOIN ingestion.observation AS alias ON alias.id = link.alias_observation_id
                JOIN ingestion.batch AS alias_batch ON alias_batch.id = alias.batch_id
                LEFT JOIN ingestion.observation_document AS alias_piece ON alias_piece.observation_id = alias.id
                JOIN ingestion.document AS alias_doc ON alias_doc.id = coalesce(alias_piece.document_id, alias_batch.document_id)
                LEFT JOIN ingestion.observation AS act
                    ON act.id = link.decision_observation_id AND act.id <> alias.id
                LEFT JOIN LATERAL (
                    SELECT jsonb_build_object(
                        'index', jsonb_build_object('url', document.index_url, 'sha256', document.index_sha256,
                            'key', document.index_document_key, 'locator', document.index_locator),
                        'xml', jsonb_build_object('url', document.xml_url, 'sha256', document.xml_sha256,
                            'key', document.xml_document_key, 'uuidLocator', document.xml_uuid_locator,
                            'versionLocator', document.xml_version_locator),
                        'filing', jsonb_build_object('url', document.export_url, 'sha256', document.export_sha256,
                            'locator', document.declaration_locator),
                        'actor', jsonb_build_object('url', document.canonical_url, 'sha256', document.canonical_sha256,
                            'locator', document.canonical_locator),
                        'validUntil', document.valid_until)::text AS proof_json
                    FROM read_model.hatvp_parliament_identity_proof AS document
                    WHERE link.method = 'exact_hatvp_parliament_declaration' AND document.reference_id = link.reference_id
                      AND (document.canonical_id, document.alias_id) = (link.canonical_id, link.alias_id)
                    LIMIT 1
                ) AS documentary ON true
            ) AS proof ON true
            WHERE requested.entity_id = @id
            ORDER BY proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id, proof.rule_version
            """, new { id }, transaction, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
        // Load attachments for the visible links within the same read snapshot.
        var links = rows.Select((row, ordinal) => new
        {
            ordinal,
            canonical_id = row.CanonicalId,
            alias_id = row.AliasId,
            method = row.Method,
            reference_id = row.ReferenceId,
            claim_observation_id = row.ClaimEvidenceId,
            decision_observation_id = row.DecisionEvidenceId,
            canonical_observation_id = row.CanonicalEvidenceId,
            alias_observation_id = row.AliasEvidenceId
        }).Where(link => link.alias_id.HasValue).ToArray();
        if (links.Length > 0)
        {
            var proofs = await connection.QueryAsync<IdentityDocumentaryPayload>(new CommandDefinition(
                DocumentaryProofsQuery, new { id, links = JsonSerializer.Serialize(links) },
                transaction, commandTimeout: 2, cancellationToken: cancellationToken));
            foreach (var proof in proofs)
            {
                rows[proof.Ordinal] = rows[proof.Ordinal] with { DocumentaryProofsJson = proof.DocumentaryProofsJson };
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    private const string DocumentaryProofsQuery = """
        WITH documentary_observations AS MATERIALIZED (
            SELECT * FROM read_model.identity_link_documentary_observation
            WHERE canonical_id = @id OR alias_id = @id
        )
        SELECT link.ordinal, pieces.proofs_json AS DocumentaryProofsJson
        FROM jsonb_to_recordset(@links::jsonb) AS link(ordinal integer, canonical_id uuid, alias_id uuid,
            method text, reference_id text, claim_observation_id bigint, decision_observation_id bigint,
            canonical_observation_id bigint, alias_observation_id bigint)
        CROSS JOIN LATERAL (
            SELECT jsonb_agg(jsonb_build_object(
                'kind', entry.kind, 'observationId', observation.id,
                'locator', CASE WHEN entry.kind = 'appointment_issuer' THEN issuer.cabinet_issuer->>'authorityLocator'
                    ELSE observation.locator END,
                'key', document.external_id, 'producer', document.producer,
                'document', document.title, 'source', document.source, 'license', document.license,
                'version', document.version, 'sha256', document.sha256, 'collectedAt', document.collected_at,
                'documentUrl', document.url,
                'contextLocator', CASE WHEN entry.kind = 'appointment_issuer' THEN issuer.cabinet_issuer->>'signatureLocator'
                    ELSE coalesce(holder.signature_locator, decision.context_locator) END,
                'url', CASE
                    WHEN entry.kind = 'appointment_issuer'
                        THEN 'https://www.legifrance.gouv.fr/jorf/id/' || decision.text_id
                    WHEN holder.observation_id IS NOT NULL
                        THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || holder.article_id
                    WHEN decision.article_id ~ '^JORFARTI[0-9]{12}$'
                        THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || decision.article_id
                    WHEN link.method IN ('lobbying_documented_management', 'lobbying_documented_cabinet')
                         AND document.source = 'lobbying'
                        THEN 'https://www.hatvp.fr/fiche-organisation/?organisation=' || substr(link.reference_id, 7)
                    ELSE document.url END) || CASE WHEN link.method = 'official_holder_attestation'
                    THEN jsonb_build_object('excerpt', coalesce(holder.article_excerpt, decision.excerpt))
                    ELSE '{}'::jsonb END ORDER BY entry.ordinal)::text AS proofs_json
            FROM (
                SELECT entry.ordinal, entry.kind, entry.observation_id
                FROM documentary_observations AS entry
                WHERE (entry.canonical_id, entry.alias_id, entry.method) = (link.canonical_id, link.alias_id, link.method)
                UNION ALL
                SELECT piece.* FROM (VALUES
                    (1, 'former_office', link.claim_observation_id),
                    (2, 'appointment', link.decision_observation_id),
                    (3, 'appointment_issuer', link.decision_observation_id)
                ) AS piece(ordinal, kind, observation_id)
                WHERE link.method = 'nominal_document' AND link.reference_id IS NULL
                UNION ALL
                SELECT piece.* FROM (VALUES
                    (1, 'official_affiliation_reference', link.canonical_observation_id),
                    (2, 'official_affiliation_mention', link.alias_observation_id)
                ) AS piece(ordinal, kind, observation_id)
                WHERE link.method = 'official_position_affiliation'
                UNION ALL
                SELECT piece.ordinal,
                       CASE WHEN piece.ordinal = 1 THEN 'cited_opinion_subject' ELSE 'citing_opinion_subject' END,
                       piece.observation_id
                FROM (
                    SELECT (row_number() OVER (ORDER BY observation.observed_on))::integer AS ordinal,
                           observation.id AS observation_id
                    FROM ingestion.observation AS observation
                    WHERE observation.id IN (link.canonical_observation_id, link.alias_observation_id)
                ) AS piece
                WHERE link.method = 'named_document_citation'
            ) AS entry
            JOIN LATERAL (
                SELECT * FROM ingestion.public_observation WHERE id = entry.observation_id LIMIT 1
            ) AS observation ON true
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = observation.id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
            LEFT JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = observation.id
            LEFT JOIN ingestion.official_holder_attestation AS holder
                ON entry.kind = 'official_holder_attestation' AND holder.observation_id = observation.id
            LEFT JOIN read_model.cabinet_appointment_issuer AS issuer
                ON entry.kind = 'appointment_issuer' AND issuer.observation_id = observation.id
            WHERE entry.kind <> 'appointment_issuer' OR issuer.observation_id IS NOT NULL
        ) AS pieces
        WHERE pieces.proofs_json IS NOT NULL
        """;

    private async Task<List<DecisionRow>> DecisionsAsync(Guid id, long after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: cancellationToken));
        var decisions = (await connection.QueryAsync<DecisionRow>(new CommandDefinition(
            EntityScope + """

            SELECT decision.observation_id AS EvidenceId, decision.subject_id AS SubjectId, decision.subject_name AS SubjectName,
                   decision.decision_kind AS DecisionKind, decision.text_id AS TextId, decision.article_id AS ArticleId,
                   decision.title, decision.excerpt, decision.published_on AS PublishedOn, decision.signed_on AS SignedOn,
                   decision.effective_on AS EffectiveOn, decision.context_locator AS ContextLocator,
                   decision.context_excerpt AS ContextExcerpt, decision.source, decision.revision, document.external_id AS DocumentKey,
                   decision.external_id AS ObservationKey, decision.locator, document.producer,
                   document.title AS Document, document.url AS DocumentUrl, document.version AS DocumentVersion,
                   document.license, proof.assertion_kind AS AssertionKind, proof.document_references AS OtherReferences,
                   detail.extracted_role_title AS ExtractedRoleTitle
            FROM entity_scope
            LEFT JOIN LATERAL (
                SELECT decision.*
                FROM (
                    SELECT direct.observation_id
                    FROM read_model.projected_nominal_decision AS direct
                    WHERE direct.subject_id IN (entity_scope.requested_id, entity_scope.canonical_id)
                      AND direct.observation_id > @after
                    UNION
                    SELECT linked.observation_id
                    FROM read_model.identity_decision_ids_from(entity_scope.canonical_id, @after) AS linked(observation_id)
                ) AS evidence
                CROSS JOIN LATERAL (
                    SELECT visible.* FROM read_model.nominal_decision AS visible
                    WHERE visible.observation_id = evidence.observation_id
                      AND (visible.publication_scope <> '' OR entity_scope.canonical_id IS NOT NULL)
                    LIMIT 1
                ) AS decision
                ORDER BY evidence.observation_id
                LIMIT @limit
            ) AS decision ON true
            LEFT JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
            LEFT JOIN ingestion.observation AS proof ON proof.id = decision.observation_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = decision.observation_id
            LEFT JOIN ingestion.document AS document ON (document.source, document.id) =
                (decision.source, coalesce(linked.document_id, decision.document_id))
            WHERE entity_scope.canonical_id IS NOT NULL OR decision.observation_id IS NOT NULL OR (@after > 0 AND EXISTS (
                SELECT FROM read_model.nominal_decision AS visible
                WHERE visible.subject_id = entity_scope.requested_id AND visible.publication_scope <> ''
                  AND visible.observation_id <= @after
            ))
            ORDER BY decision.observation_id
            """, new { id, after, limit }, transaction, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
        await transaction.CommitAsync(cancellationToken);
        return decisions;
    }

    private sealed record IdentityLinkRow(Guid CanonicalId, Guid? AliasId, long? ClaimEvidenceId, long? DecisionEvidenceId,
        string? ClaimLocator, string? DecisionLocator, string? ReferenceId, int? RuleVersion, string? Method,
        string? ProviderEntityId, long? CanonicalEvidenceId, string? CanonicalLocator, long? CanonicalDocumentId,
        string? CanonicalDocumentKey, string? CanonicalSource, long? AliasEvidenceId, string? AliasLocator,
        long? AliasDocumentId, string? AliasDocumentKey, string? AliasSource, string? HatvpProofJson,
        string? DocumentaryProofsJson);

    private sealed record IdentityDocumentaryPayload(int Ordinal, string? DocumentaryProofsJson);

    private sealed record DecisionRow(long? EvidenceId, Guid? SubjectId, string? SubjectName, string? DecisionKind,
        string? TextId, string? ArticleId, string? Title, string? Excerpt, DateOnly? PublishedOn, DateOnly? SignedOn,
        DateOnly? EffectiveOn, string? ContextLocator, string? ContextExcerpt, string? Source, long? Revision,
        string? DocumentKey, string? ObservationKey, string? Locator, string? Producer, string? Document,
        string? DocumentUrl, string? DocumentVersion, string? License, string? AssertionKind, Array? OtherReferences,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExtractedRoleTitle);
}
