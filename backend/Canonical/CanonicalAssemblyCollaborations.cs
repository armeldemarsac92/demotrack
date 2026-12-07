using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalAssemblyCollaborations(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/collaborations");
        routes.MapGet("", async (string? q, string? mode, int? page, int? pageSize, CanonicalAssemblyCollaborations reads,
            CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is < 2 or > 120)
                return InvalidQuery();
            if (mode is not null)
                return InvalidMode();

            var number = page ?? 1;
            var size = pageSize ?? 25;
            if (number is < 1 or > 2000 || size is < 1 or > 100)
                return Results.BadRequest(new { message = "Pagination invalide." });

            var matches = await reads.SearchAsync(query, (number - 1) * size, size + 1, token);
            return Results.Ok(new { items = matches.Take(size), page = number, pageSize = size, hasMore = matches.Length > size });
        });

        routes.MapGet("/export", async (string? q, string? mode, string? format, CanonicalAssemblyCollaborations reads,
            CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is < 2 or > 120)
                return InvalidQuery();
            if (mode is not null)
                return InvalidMode();

            if (format is not (null or "json" or "csv"))
                return Results.BadRequest(new { message = "Format d’export invalide." });

            const int resultLimit = 100;
            const string scope = "assemblee-collaboration-search";
            var criteria = new { q = query };
            var matches = await reads.SearchAsync(query, 0, resultLimit + 1, token);
            var items = matches.Take(resultLimit).ToArray();
            var truncated = matches.Length > resultLimit;
            var generatedAt = DateTimeOffset.UtcNow;
            return format == "csv"
                ? SearchExport.CollaborationsCsv(items, criteria, generatedAt, scope, resultLimit, truncated)
                : Results.Ok(new { items, truncated, criteria, generatedAt, scope, resultLimit });
        });
    }

    private static string SearchTerm(string? query) => query?.Trim().ToLowerInvariant() ?? "";

    private static IResult InvalidQuery() =>
        Results.BadRequest(new { message = "Indiquez un nom de 2 à 120 caractères." });

    private static IResult InvalidMode() =>
        Results.BadRequest(new { message = "Mode de recherche invalide." });

    private async Task<Dictionary<string, object?>[]> SearchAsync(string query, int skip, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = await connection.QueryAsync<Collaboration>(new CommandDefinition("""
            SELECT proof.source_record_id AS Id, mention.given_name AS GivenName, mention.family_name AS FamilyName,
                   deputy.entity_id AS DeputyId, deputy.display_name AS DeputyName, deputy.source_record_id AS DeputyExternalId,
                   mandate.external_id AS MandateId, mandate.source_record_id AS MandateExternalId,
                   detail.effective_from::text AS StartDate, detail.effective_to::text AS EndDate,
                   proof.observed_on::text AS ObservedAt,
                   role.source, role.revision, proof.external_id AS ObservationKey, proof.locator,
                   document.external_id AS DocumentKey, document.title, document.producer, document.url, document.version,
                   split_part(document.version, ':', 1) AS Filename, document.license, document.collected_at AS CollectedAt,
                   document.published_on::text AS PublishedAt, document.provider_updated_at AS UpdatedAt
            FROM ingestion.public_parliamentary_collaboration AS role
            JOIN read_model.projected_identity AS collaborator ON collaborator.entity_id = role.person_id
            JOIN ingestion.person_observation AS mention ON mention.observation_id = collaborator.observation_id
            JOIN read_model.projected_identity AS deputy ON deputy.entity_id = role.employer_person_id
            JOIN read_model.projected_position AS mandate ON mandate.observation_id = role.employer_position_observation_id
            JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
            JOIN ingestion.observation AS proof ON proof.id = role.observation_id
            JOIN ingestion.document AS document ON document.id = role.document_id
            WHERE strpos(lower(mention.given_name || ' ' || mention.family_name), @query) > 0
               OR strpos(lower(mention.family_name || ' ' || mention.given_name), @query) > 0
               OR strpos(lower(deputy.display_name), @query) > 0
            ORDER BY mention.family_name COLLATE "C", mention.given_name COLLATE "C",
                     deputy.display_name COLLATE "C", proof.source_record_id COLLATE "C"
            OFFSET @skip LIMIT @limit
            """, new { query, skip, limit }, commandTimeout: 2, cancellationToken: token));
        return rows.Select(ToPublicResult).ToArray();
    }

    private static Dictionary<string, object?> ToPublicResult(Collaboration row)
    {
        var collectedAt = row.CollectedAt.ToString("O", CultureInfo.InvariantCulture);
        var proofKey = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(row.ObservationKey));
        var evidence = new Dictionary<string, object?>
        {
            ["id"] = FormattableString.Invariant($"pg1:position:{row.Source}:{row.Revision}:{proofKey}"),
            ["publicReference"] = true,
            ["producer"] = row.Producer,
            ["dataset"] = row.Title,
            ["title"] = row.Title,
            ["externalId"] = row.DocumentKey,
            ["observationKey"] = row.ObservationKey,
            ["url"] = row.Url,
            ["version"] = row.Version,
            ["filename"] = row.Filename,
            ["license"] = row.License,
            ["collectedAt"] = collectedAt,
            ["publishedAt"] = row.PublishedAt,
            ["updatedAt"] = row.UpdatedAt,
            ["locator"] = row.Locator,
            ["nature"] = "parliamentary-record"
        };
        return new Dictionary<string, object?>
        {
            ["id"] = row.Id,
            ["kind"] = "parliamentary-collaboration",
            ["givenName"] = row.GivenName,
            ["familyName"] = row.FamilyName,
            ["deputyId"] = row.DeputyId.ToString(),
            ["deputyName"] = row.DeputyName,
            ["deputyExternalId"] = row.DeputyExternalId,
            ["mandateId"] = row.MandateId,
            ["mandateExternalId"] = row.MandateExternalId,
            ["startDate"] = row.StartDate,
            ["endDate"] = row.EndDate,
            ["observedAt"] = row.ObservedAt,
            ["sources"] = new[] { evidence }
        };
    }

    private sealed record Collaboration(string Id, string GivenName, string FamilyName, Guid DeputyId, string DeputyName,
        string DeputyExternalId, string MandateId, string MandateExternalId, string? StartDate, string? EndDate,
        string? ObservedAt, string Source,
        long Revision, string ObservationKey, string Locator, string DocumentKey, string Title, string Producer, string Url,
        string Version, string Filename, string License, DateTime CollectedAt, string? PublishedAt, DateTime? UpdatedAt);
}
