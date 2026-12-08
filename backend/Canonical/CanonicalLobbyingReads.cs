using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalLobbyingReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/canonical/entities/{id:guid}/lobbying", async (Guid id, string? view, long? after,
            int? limit, CanonicalLobbyingReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var sql = view switch
            {
                null or "activities" => Activities,
                "exercises" => Exercises,
                "clients" => Clients,
                _ => null
            };
            if (sql is null)
                return Results.BadRequest();

            return await reads.ReadAsync(sql, id, view ?? "activities", after ?? 0, limit ?? 15, token);
        });
    }

    private async Task<IResult> ReadAsync(string sql, Guid id, string view, long after, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = (await connection.QueryAsync<LobbyingRow>(new CommandDefinition(sql,
            new { id, after, limit = limit + 1 }, commandTimeout: 2, cancellationToken: token))).AsList();
        if (rows.Count == 0)
            return Results.NotFound();

        return Results.Ok(new
        {
            organization = new { id, name = rows[0].OrganizationName },
            items = rows.Where(row => row.ObservationId.HasValue).Take(limit).Select(row => row.ToItem(view)),
            next = rows.Count > limit ? rows[limit - 1].ObservationId?.ToString(CultureInfo.InvariantCulture) : null
        });
    }

    // The left join preserves the visible registrant on an empty page in the same statement snapshot.
    private const string PageStart = """
        SELECT organization.display_name AS OrganizationName, page.*
        FROM read_model.lobbying_registrant AS registrant
        JOIN ingestion.organization_observation AS organization
            ON (organization.batch_id, organization.source_entity_id) = (registrant.batch_id, registrant.organization_key)
        LEFT JOIN LATERAL (
            SELECT item.observation_id AS ObservationId, item.external_id AS ObservationKey,
                   item.source, item.revision, item.locator, item.assertion_kind AS AssertionKind, item.observed_on AS ObservedOn,
                   document.id AS DocumentId, document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.version AS DocumentVersion, document.license, document.collected_at AS CollectedAt,
                   document.provider_updated_at AS UpdatedAt,

        """;

    private const string PageEnd = """

            JOIN ingestion.document AS document ON (document.source, document.id) = (item.source, item.document_id)
            WHERE item.organization_id = registrant.organization_id AND item.batch_id = registrant.batch_id
              AND item.organization_key = registrant.organization_key AND item.observation_id > @after
            ORDER BY item.observation_id LIMIT @limit
        ) AS page ON true
        WHERE registrant.organization_id = @id
        """;

    private const string PageOrder = "\nORDER BY page.ObservationId";

    private const string Activities = PageStart + """
                   item.activity_id AS ActivityId, item.exercise_id AS ExerciseId, item.subject, item.domains,
                   item.published_at AS PublishedAt, exercise.starts_on AS StartsOn, exercise.ends_on AS EndsOn,
                   (SELECT jsonb_agg(jsonb_build_object(
                       'locator', action.locator, 'types', action.types, 'decisionTypes', action.decision_types,
                       'publicOfficialCategories', action.public_official_categories
                   ) ORDER BY action.ordinal)::text
                    FROM ingestion.lobbying_action_detail AS action
                    WHERE action.activity_observation_id = item.observation_id) AS ActionsJson
            FROM read_model.lobbying_activity AS item
            JOIN read_model.lobbying_exercise AS exercise
                ON (exercise.batch_id, exercise.observation_id) = (item.batch_id, item.exercise_observation_id)
        """ + PageEnd + PageOrder;

    private const string Exercises = PageStart + """
                   item.exercise_id AS ExerciseId, item.starts_on AS StartsOn, item.ends_on AS EndsOn,
                   item.published_at AS PublishedAt, item.expense_band_euro AS ExpenseBandEuro
            FROM read_model.lobbying_exercise AS item
        """ + PageEnd + PageOrder;

    private const string Clients = "WITH client_page AS MATERIALIZED (\n" + PageStart + """
                   item.client_name AS ClientName, item.identifier_type AS IdentifierType, item.identifier,
                   item.is_former AS IsFormer
            FROM read_model.lobbying_client AS item
        """ + PageEnd + """

        )
        SELECT client_page.*, resolved.legal_unit_id AS ClientOrganizationId
        FROM client_page
        LEFT JOIN LATERAL (
            SELECT relation.legal_unit_id
            FROM read_model.lobbying_client_relation AS relation
            WHERE relation.client_observation_id = client_page.ObservationId AND relation.registrant_id = @id
            LIMIT 1
        ) AS resolved ON true
        ORDER BY client_page.ObservationId
        """;

    private sealed class LobbyingRow
    {
        public string OrganizationName { get; set; } = "";
        public long? ObservationId { get; set; }
        public string ObservationKey { get; set; } = "";
        public string Source { get; set; } = "";
        public long Revision { get; set; }
        public string Locator { get; set; } = "";
        public string AssertionKind { get; set; } = "";
        public DateOnly? ObservedOn { get; set; }
        public long DocumentId { get; set; }
        public string Producer { get; set; } = "";
        public string Document { get; set; } = "";
        public string DocumentUrl { get; set; } = "";
        public string DocumentVersion { get; set; } = "";
        public string License { get; set; } = "";
        public DateTime CollectedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? ActivityId { get; set; }
        public long? ExerciseId { get; set; }
        public string? Subject { get; set; }
        public string[]? Domains { get; set; }
        public string? ActionsJson { get; set; }
        public string? ExpenseBandEuro { get; set; }
        public DateTime? PublishedAt { get; set; }
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string? ClientName { get; set; }
        public string? IdentifierType { get; set; }
        public string? Identifier { get; set; }
        public bool? IsFormer { get; set; }
        public Guid? ClientOrganizationId { get; set; }

        public object ToItem(string view)
        {
            var observationId = ObservationId?.ToString(CultureInfo.InvariantCulture);
            var proof = new
            {
                ObservationKey, Source, Revision, Locator, AssertionKind, ObservedOn, DocumentId, Producer, Document,
                DocumentUrl, DocumentVersion, License, CollectedAt, UpdatedAt, otherReferences = Array.Empty<string>()
            };
            return view switch
            {
                "activities" => new
                {
                    observationId, ActivityId, ExerciseId, Subject, Domains, PublishedAt, StartsOn, EndsOn,
                    actions = ActionsJson is { } json
                        ? JsonSerializer.Deserialize<LobbyingActionDetails[]>(json, JsonSerializerOptions.Web) ?? []
                        : [],
                    proof
                },
                "exercises" => new { observationId, ExerciseId, StartsOn, EndsOn, PublishedAt, ExpenseBandEuro, proof },
                _ => new { observationId, name = ClientName, IdentifierType, Identifier, IsFormer, ClientOrganizationId, proof }
            };
        }
    }
}
