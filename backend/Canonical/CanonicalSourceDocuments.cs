using System.Globalization;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalSourceDocuments
{
    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/sources");
        routes.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });

        routes.MapGet("", async (string? page, string? pageSize, NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!int.TryParse(page ?? "1", CultureInfo.InvariantCulture, out var number) || number is < 1 or > 2000
                || !int.TryParse(pageSize ?? "25", CultureInfo.InvariantCulture, out var size) || size is < 1 or > 100)
                return Results.BadRequest(new { message = "Pagination invalide." });

            var rows = await CanonicalDirectoryReads.ReadRowsAsync<SourceDocument>(dataSource, CatalogueSql,
                new { offset = (number - 1) * size, limit = size + 1 }, token);
            return Results.Ok(new { items = rows.Take(size), page = number, pageSize = size, hasMore = rows.Count > size });
        });

        routes.MapGet("/{id}", async (string id, NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (id.Length is < 1 or > 128 || id.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not (':' or '-' or '_' or ' ')))
                return Results.BadRequest(new { message = "Identifiant invalide." });

            var document = (await CanonicalDirectoryReads.ReadRowsAsync<SourceDocument>(dataSource, DocumentSql,
                new { id }, token)).SingleOrDefault();
            return document is null ? Results.NotFound() : Results.Ok(document);
        });
    }

    private static string DocumentFields(string id) => $"""
        SELECT DISTINCT ON (key.id) {id} AS Id, document.source AS Connector, document.title AS Title, document.producer AS Producer,
               CASE document.source
                   WHEN 'hatvp' THEN 'Contenu des déclarations publiées des responsables publics'
                   WHEN 'lobbying' THEN 'Répertoire des représentants d’intérêts'
                   WHEN 'decp' THEN 'Données essentielles de la commande publique - fichiers consolidés'
                   WHEN 'entreprises' THEN 'API Recherche d’entreprises'
                   WHEN 'ethics' THEN 'Délibérations et avis'
                   WHEN 'recusals' THEN 'Registre de prévention des conflits d’intérêts'
                   WHEN 'recusals-stock' THEN 'JORF – Lois et décrets'
                   WHEN 'ecologie-biographies' THEN 'Notices biographiques des ministres'
                   WHEN 'bercy-biographies' THEN 'Communiqués de nomination'
                   ELSE document.title END AS Dataset,
               CASE document.source
                   WHEN 'entreprises' THEN split_part(key.id, ':', 2)
                   WHEN 'decp' THEN split_part(key.id, ':', 2)
                   WHEN 'senat-amendments' THEN split_part(document.version, ':', 1)
                   ELSE document.external_id END AS ExternalId,
               document.url AS Url,
               document.license AS License, document.sha256 AS Sha256, document.collected_at AS CollectedAt,
               document.published_on::text AS PublishedAt, document.provider_updated_at AS UpdatedAt,
               CASE WHEN document.source = 'senat-amendments' THEN '{AmendmentsConnector.AmeliEntry}'
                    WHEN document.source = 'recusals-stock' AND document.external_id ~ '^JORFARTI[0-9]+$'
                        THEN split_part(document.version, ':', 1)
                    WHEN document.external_id ~ '^[^:/]+\.(json|rdf|zip|xml|csv|pdf|tar\.gz)$' THEN document.external_id
                    ELSE substring(document.url FROM '/([^/?#]+\.(?:json|rdf|zip|xml|csv|pdf|tar\.gz))$') END AS Filename
        FROM ingestion.document AS document
        CROSS JOIN LATERAL (
            SELECT coalesce(document.public_key, ingestion.legacy_public_document_key(document.source, document.external_id,
                document.version, document.sha256)) COLLATE "C" AS id
        ) AS key
        """;

    private const string JorfStockDocument = "document.source = 'jorf' AND starts_with(document.external_id, 'Freemium_jorf_global_')";

    private const string VisibleDocument = $$"""
        AND document.url !~ '^urn:demotrack:'
        AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id OFFSET 0)
        AND CASE WHEN {{JorfStockDocument}} THEN read_model.jorf_stock_is_public(document.id) ELSE EXISTS (
            SELECT FROM read_model.biography_attachment AS attachment WHERE attachment.document_id = document.id OFFSET 0
        ) OR EXISTS (
            SELECT FROM (
                SELECT projected.observation_id FROM read_model.source_document_projected_proof AS projected
                WHERE projected.document_id = document.id
                UNION ALL
                SELECT filing.observation_id FROM knowledge.current_filing AS filing
                WHERE filing.document_id = document.id
                UNION ALL
                SELECT linked.observation_id FROM ingestion.observation_document AS linked
                JOIN ingestion.observation AS observed ON observed.id = linked.observation_id
                WHERE linked.document_id = document.id AND observed.kind NOT IN ('recusal', 'ethics_opinion')
                UNION ALL
                -- A linked file may be shared by multiple revisions of the same
                -- catalogue. Select only retained decisions before testing visibility.
                SELECT record.observation_id FROM read_model.prevention_record AS record
                LEFT JOIN ingestion.observation_document AS attached ON attached.observation_id = record.observation_id
                WHERE record.source = document.source
                  AND (record.document_id = document.id OR attached.document_id = document.id)
                UNION ALL
                SELECT proof.id FROM ingestion.batch AS batch
                JOIN LATERAL (
                    SELECT WHERE EXISTS (
                        SELECT FROM knowledge.published_revision AS published
                        WHERE (published.source, published.scope, published.revision) =
                              (batch.source, batch.publication_scope, batch.revision) AND published.visible
                    ) OR EXISTS (
                        SELECT FROM ingestion.source_scope AS accepted
                        JOIN knowledge.scope_projection AS published USING (source, scope, revision)
                        WHERE (accepted.source, accepted.scope, accepted.revision) =
                              (batch.source, batch.publication_scope, batch.revision)
                    ) LIMIT 1
                ) AS published ON true
                JOIN LATERAL (
                    SELECT observed.id FROM ingestion.observation AS observed
                    WHERE observed.batch_id = batch.id AND observed.visibility = 'public'
                      AND observed.kind NOT IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'recusal', 'ethics_opinion') OFFSET 0
                ) AS proof ON true
                WHERE batch.document_id = document.id
            ) AS candidate
            JOIN LATERAL (
                SELECT observed.id, observed.kind,
                       CASE WHEN batch.publication_scope = '' THEN false
                           WHEN observed.kind = 'organization' THEN EXISTS (
                               SELECT FROM read_model.legal_unit_directory WHERE observation_id = observed.id OFFSET 0)
                           WHEN observed.kind = 'amendment' THEN EXISTS (
                               SELECT FROM read_model.parliament_amendment WHERE observation_id = observed.id OFFSET 0)
                           WHEN observed.kind = 'public_contract' THEN EXISTS (
                               SELECT FROM read_model.public_contract_evidence WHERE observation_id = observed.id OFFSET 0)
                           ELSE false END AS scoped,
                       CASE WHEN batch.publication_scope = '' THEN EXISTS (
                           SELECT FROM knowledge.source_projection AS current
                           WHERE current.source = batch.source AND (current.revision = batch.revision OR
                               (observed.kind IN ('person','organization','position','relationship','nominal_decision','recusal','ethics_opinion')
                                AND current.revision > batch.revision))
                       ) ELSE EXISTS (
                           SELECT FROM knowledge.published_revision AS current
                           WHERE (current.source, current.scope, current.revision) =
                                 (batch.source, batch.publication_scope, batch.revision) AND current.visible OFFSET 0
                       ) END AS published
                FROM ingestion.observation AS observed
                JOIN ingestion.batch AS batch ON batch.id = observed.batch_id AND batch.source = document.source
                WHERE observed.id = candidate.observation_id AND observed.visibility = 'public'
                LIMIT 1
            ) AS proof ON true
            WHERE (document.source NOT IN ('biographies', 'ecologie-biographies', 'bercy-biographies') OR proof.kind = 'position')
              AND CASE WHEN document.source = 'decp' THEN proof.kind = 'public_contract' AND EXISTS (
                  SELECT FROM read_model.public_contract_evidence WHERE observation_id = proof.id OFFSET 0
              ) WHEN proof.scoped THEN true WHEN proof.published THEN
                  CASE proof.kind
                      WHEN 'person' THEN EXISTS (SELECT FROM read_model.identity WHERE observation_id = proof.id OFFSET 0)
                      WHEN 'organization' THEN EXISTS (SELECT FROM read_model.published_identity WHERE observation_id = proof.id OFFSET 0)
                      WHEN 'position' THEN read_model.career_position_is_public(proof.id)
                      WHEN 'nominal_decision' THEN EXISTS (
                          SELECT FROM read_model.nominal_decision WHERE observation_id = proof.id OFFSET 0)
                      WHEN 'institutional_attachment' THEN EXISTS (
                          SELECT FROM read_model.institutional_attachment WHERE observation_id = proof.id OFFSET 0)
                      WHEN 'relationship' THEN EXISTS (SELECT FROM read_model.relationship WHERE observation_id = proof.id OFFSET 0)
                      ELSE read_model.source_document_typed_proof_is_public(proof.id, proof.kind) END
                  ELSE false END
              AND EXISTS (SELECT FROM ingestion.public_observation AS observed WHERE observed.id = proof.id OFFSET 0)
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation_document AS linked
                  JOIN ingestion.withdrawn_document AS cited ON cited.id = linked.document_id
                  WHERE linked.observation_id = proof.id OFFSET 0
              )
        ) END
        """;

    private const string EditionOrder = "key.id, document.collected_at DESC, document.id DESC";
    private static readonly string CatalogueSql = $"""
        {DocumentFields("key.id")}
        WHERE length(key.id) <= 128 AND key.id ~ '^[A-Za-z0-9:_ -]+$'
        {VisibleDocument}
        ORDER BY {EditionOrder} OFFSET @offset LIMIT @limit
        """;

    private static readonly string DocumentSql = $"""
        {DocumentFields("@id")}
        WHERE (key.id = @id OR ({JorfStockDocument} AND key.id = @id || ':rules:8'))
        {VisibleDocument}
        ORDER BY {EditionOrder} LIMIT 1
        """;

    private sealed class SourceDocument
    {
        public string Id { get; init; } = "";
        public string Connector { get; init; } = "";
        public string Title { get; init; } = "";
        public string Producer { get; init; } = "";
        public string Dataset { get; init; } = "";
        public string ExternalId { get; init; } = "";
        public string Url { get; init; } = "";
        public string License { get; init; } = "";
        public string Sha256 { get; init; } = "";
        public DateTime CollectedAt { get; init; }
        public DateTime? UpdatedAt { get; init; }
        public string? PublishedAt
        {
            get => Connector == AmendmentsConnector.SenatSource ? UpdatedAt?.ToString("O", CultureInfo.InvariantCulture) : field;
            init;
        }
        public string? Filename { get; init; }
        public bool Imported => true;
    }
}
