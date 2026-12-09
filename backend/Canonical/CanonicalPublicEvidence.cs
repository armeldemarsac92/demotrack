using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalPublicEvidence(NpgsqlDataSource dataSource)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/canonical/sources/{id}", async (string id, CanonicalPublicEvidence reads,
            HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var reference = Parse(id);
            if (reference is null)
                return Results.NotFound();

            var evidence = await reads.FindAsync(reference, token);
            return evidence is null ? Results.NotFound() : Results.Ok(new
            {
                id,
                evidence.Title,
                evidence.Producer,
                dataset = reference.Source,
                evidence.ExternalId,
                observationKey = reference.ObservationKey,
                evidence.Url,
                evidence.Version,
                evidence.License,
                evidence.CollectedAt,
                evidence.PublishedAt,
                evidence.UpdatedAt,
                evidence.ObservedAt,
                evidence.Locator,
                locators = evidence.ContextLocator is { Length: > 0 } contextLocator && contextLocator != evidence.Locator
                    ? new[] { contextLocator, evidence.Locator } : null,
                evidence.Excerpt,
                evidence.References,
                nature = evidence.AssertionKind switch
                {
                    "official_record" => "administrative",
                    "official_decision" => "official-act",
                    "declaration" => "declaration",
                    _ => "observation"
                }
            });
        });
    }

    private static Reference? Parse(string id)
    {
        if (id.Length > 2200 || id.Split(':') is not ["pg1", var scope, var source, var version, var key]
            || source.Length is < 1 or > 64 || source.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            || !ParseNumber(version, out var revision)
            || key.Length is < 1 or > 2048 || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            return null;

        long? edgeId = null;
        if (scope.StartsWith("edge-", StringComparison.Ordinal) && ParseNumber(scope[5..], out var edge))
        {
            edgeId = edge;
            scope = "graph";
        }
        else if (scope is not ("entity" or "position" or "decision" or "interest"))
        {
            return null;
        }

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(key);
            if (WebEncoders.Base64UrlEncode(bytes) != key)
                return null;
            var observationKey = StrictUtf8.GetString(bytes);
            return observationKey.Contains('\0') ? null : new Reference(scope, source, revision, observationKey, edgeId);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool ParseNumber(string value, out long number) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && value[0] != '0';

    private async Task<DocumentaryEvidence?> FindAsync(Reference reference, CancellationToken cancellationToken)
    {
        var publication = reference.Scope switch
        {
            "entity" => EntityPublication,
            "position" => PositionPublication,
            "decision" => DecisionPublication,
            "interest" => InterestPublication,
            "graph" => GraphPublication,
            _ => throw new InvalidOperationException()
        };
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<DocumentaryEvidence>(new CommandDefinition(
            EvidenceQuery + "\n" + publication, reference, commandTimeout: 2, cancellationToken: cancellationToken));
    }

    // The source/revision and the exact observation key resolve through two unique indexes.
    // The public observation view also excludes withdrawals recorded before the next projection.
    private const string EvidenceQuery = """
        WITH candidate AS MATERIALIZED (
            SELECT key.id, batch.source, batch.revision, batch.publication_scope, batch.document_id
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS key ON (key.batch_id, key.external_id) = (batch.id, @ObservationKey)
            WHERE (batch.source, batch.revision) = (@Source, @Revision)
        )
        SELECT document.title, document.producer, document.external_id AS ExternalId,
               document.url, document.version, document.license, document.collected_at AS CollectedAt,
               coalesce(position.source_published_on, decision.published_on, document.published_on)::text AS PublishedAt,
               document.provider_updated_at AS UpdatedAt, observation.observed_on::text AS ObservedAt,
               observation.locator, decision.context_locator AS ContextLocator,
               coalesce(decision.excerpt, interest.issuer_name) AS Excerpt,
               observation.assertion_kind AS AssertionKind, observation.document_references AS References
        FROM candidate
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = candidate.id LIMIT 1
        ) AS observation
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = candidate.id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (candidate.source, coalesce(linked.document_id, candidate.document_id))
        LEFT JOIN ingestion.position_observation AS position ON position.observation_id = candidate.id
        LEFT JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = candidate.id
        LEFT JOIN ingestion.interest_observation AS interest ON interest.observation_id = candidate.id
        WHERE NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE (withdrawal.source, withdrawal.scope, withdrawal.external_id) = (document.source, 'document', document.external_id)
        )
        """;

    private const string EntityPublication = """
        AND EXISTS (
            SELECT FROM knowledge.identity_evidence AS binding
            JOIN read_model.identity AS identity ON identity.entity_id = binding.entity_id
            WHERE binding.observation_id = candidate.id AND identity.source = candidate.source
              AND CASE WHEN candidate.publication_scope = '' THEN
                  (identity.observation_id, identity.revision) = (candidate.id, candidate.revision)
                  ELSE read_model.graph_scope_is_current(candidate.source, candidate.publication_scope, candidate.revision)
              END
              -- Those organization profiles use the founding position as their proof.
              AND (identity.kind <> 'organization'
                   OR identity.source NOT IN ('hatvp', 'biographies', 'ecologie-biographies', 'bercy-biographies'))
              AND CASE WHEN identity.source = 'entreprises' THEN
                  read_model.search_identity_is_current(identity.entity_id)
                  AND ingestion.legal_unit_has_public_attestation(right(identity.source_entity_id, 9))
                  AND EXISTS (
                      SELECT FROM read_model.legal_unit_status AS status
                      WHERE status.siren = right(identity.source_entity_id, 9) AND status.outcome = 'checked'
                  )
              WHEN candidate.publication_scope = '' THEN EXISTS (
                  SELECT FROM knowledge.source_projection AS published
                  WHERE published.source = candidate.source AND published.revision >= candidate.revision
              ) ELSE true END
        )
        """;

    private const string PositionPublication = """
        AND CASE WHEN candidate.publication_scope = '' THEN EXISTS (
            SELECT FROM knowledge.source_projection AS published
            WHERE (published.source, published.revision) = (candidate.source, candidate.revision)
        ) ELSE EXISTS (
            SELECT FROM knowledge.scope_projection AS projected
            JOIN ingestion.source_scope AS accepted USING (source, scope, revision)
            WHERE (projected.source, projected.scope, projected.revision) =
                (candidate.source, candidate.publication_scope, candidate.revision)
        ) END
        AND read_model.position_proof_is_public(observation.id)
        """;

    private const string DecisionPublication = """
        AND EXISTS (
            SELECT FROM read_model.nominal_decision AS decision
            WHERE (decision.observation_id, decision.source, decision.revision) =
                (candidate.id, candidate.source, candidate.revision)
              AND CASE WHEN candidate.publication_scope <> '' THEN true ELSE EXISTS (
                  SELECT FROM knowledge.source_projection AS published
                  CROSS JOIN LATERAL read_model.resolve_graph_node(decision.subject_id) AS subject
                  WHERE published.source = candidate.source AND candidate.revision <= published.revision
              ) END
        )
        """;

    private const string InterestPublication = """
        AND EXISTS (
            SELECT FROM read_model.interest AS interest
            WHERE (interest.observation_id, interest.source, interest.revision) =
                (candidate.id, candidate.source, candidate.revision)
        )
        """;

    private const string GraphPublication = """
        AND EXISTS (
            SELECT FROM (
                SELECT edge.from_id, edge.to_id
                FROM read_model.graph_edge AS edge
                WHERE (edge.edge_id, edge.observation_id, edge.source, edge.revision) =
                    (@EdgeId, candidate.id, candidate.source, candidate.revision)
        """ + "\n" + CanonicalGraphSession.OrdinaryEdgePublication + "\n" + """
                UNION ALL
                SELECT edge.from_id, edge.to_id
                FROM read_model.declared_employment_graph_edge AS edge
                JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (edge.source, edge.revision)
                WHERE (edge.edge_id, edge.observation_id, edge.source, edge.revision) =
                    (@EdgeId, candidate.id, candidate.source, candidate.revision)
                UNION ALL
                SELECT legal_proof.from_id, legal_proof.to_id
                FROM read_model.organization_legal_graph_proof AS legal_proof
                WHERE legal_proof.edge_id = @EdgeId
                  AND candidate.id IN (legal_proof.claim_observation_id, legal_proof.legal_unit_observation_id)
            ) AS edge
            CROSS JOIN LATERAL read_model.resolve_graph_node(edge.from_id) AS origin
            CROSS JOIN LATERAL read_model.resolve_graph_node(edge.to_id) AS destination
            WHERE origin.entity_id <> destination.entity_id
        )
        """;

    private sealed record Reference(string Scope, string Source, long Revision, string ObservationKey, long? EdgeId);

    private sealed class DocumentaryEvidence
    {
        public string Title { get; set; } = "";
        public string Producer { get; set; } = "";
        public string ExternalId { get; set; } = "";
        public string Url { get; set; } = "";
        public string Version { get; set; } = "";
        public string License { get; set; } = "";
        public DateTime CollectedAt { get; set; }
        public string? PublishedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? ObservedAt { get; set; }
        public string Locator { get; set; } = "";
        public string? ContextLocator { get; set; }
        public string? Excerpt { get; set; }
        public string AssertionKind { get; set; } = "";
        public string[] References { get; set; } = [];
    }
}
