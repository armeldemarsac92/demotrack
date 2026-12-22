using System.Data;
using Dapper;
using System.Globalization;
using System.Text.Json;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalLobbyingReads
{
    internal const string ActivityKind = "lobbying_activity";
    internal const string ExerciseKind = "lobbying_exercise";
    internal const string ClientKind = "lobbying_client";

    public static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        canonical.MapGet("/entities/{id}/lobbying", (string id, string? view, long? after, int? limit,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            ReadAsync(id, view, after, limit, null, null, false, dataSource, response, token));

        app.MapGet("/api/organizations/{id}/lobbying", (string id, int? page, int? pageSize,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            ReadAsync(id, "activities", null, null, page, pageSize, true, dataSource, response, token));

        app.MapGet("/api/organizations/{id}/lobbying/exercises", (string id, int? page, int? pageSize,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            ReadAsync(id, "exercises", null, null, page, pageSize, true, dataSource, response, token));

        app.MapGet("/api/organizations/{id}/lobbying/clients", (string id, int? page, int? pageSize,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
            ReadAsync(id, "clients", null, null, page, pageSize, true, dataSource, response, token));
    }

    private static async Task<IResult> ReadAsync(string id, string? view, long? after, int? limit, int? page, int? pageSize,
        bool legacy, NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token)
    {
        response.Headers.CacheControl = "no-store";
        if (id.Length is < 1 or > 128 ||
            !id.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or ' '))
            return Results.BadRequest(new { message = "Identifiant invalide." });

        if (view is not (null or "activities" or "exercises" or "clients") || after is < 0 || limit is < 1 or > 100)
            return Results.BadRequest();

        var number = page ?? 1;
        var size = legacy ? pageSize ?? 25 : limit ?? 15;
        if (number is < 1 or > 2000 || size is < 1 or > 100)
            return Results.BadRequest(new { message = "Pagination invalide." });

        const string prefix = "canonical:organization:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        var uuid = Guid.TryParse(key, out var guid) ? (Guid?)guid : null;
        view ??= "activities";
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
        var requested = uuid ?? await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT (array_agg(identity.id))[1] FROM knowledge.identity AS identity
            WHERE identity.kind = 'organization' AND identity.source_entity_id = @key
            HAVING count(*) = 1
            """, new { key }, transaction, cancellationToken: token));
        if (requested is null)
            return Results.NotFound();
        var direct = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM read_model.lobbying_registrant AS registrant
                JOIN read_model.projected_identity AS entry ON entry.entity_id = registrant.organization_id
                WHERE registrant.organization_id = @requested)
            """, new { requested }, transaction, cancellationToken: token));
        var fallback = direct ? null : await new GraphIdentityReads(connection, transaction, token).ResolveAsync(requested.Value);
        var rows = (await connection.QueryAsync<LobbyingRow>(new CommandDefinition(PageSql(view, legacy),
            new
            {
                id = requested,
                FallbackId = fallback?.Id,
                FallbackKind = fallback?.Kind,
                FallbackName = fallback?.Name,
                after = after ?? 0,
                skip = (number - 1) * size,
                limit = size + 1,
                legacy
            },
            transaction, commandTimeout: 2, cancellationToken: token))).AsList();
        if (rows.Count == 0)
            return Results.NotFound();

        var items = rows.Where(row => row.ObservationId.HasValue).Take(size);
        var hasMore = rows.Count > size;
        return legacy
            ? Results.Ok(new { items = items.Select(row => row.LegacyItem(view)), page = number, pageSize = size, hasMore })
            : Results.Ok(new
            {
                organization = new { id = rows[0].OrganizationId, name = rows[0].OrganizationName },
                items = items.Select(row => row.CanonicalItem(view)),
                next = hasMore ? rows[size - 1].ObservationId?.ToString(CultureInfo.InvariantCulture) : null
            });
    }

    private static string PageSql(string view, bool legacy)
    {
        var activities = view == "activities";
        var clients = view == "clients";
        var itemTable = view switch
        {
            "activities" => "read_model.lobbying_activity",
            "clients" => "read_model.lobbying_client",
            _ => "read_model.lobbying_exercise"
        };
        var exerciseJoin = activities ? """
            JOIN ingestion.lobbying_exercise_observation AS exercise ON exercise.observation_id = item.exercise_observation_id
            JOIN ingestion.observation AS filing ON filing.id = exercise.observation_id
            """ : "";
        var exercise = activities ? "exercise" : "item";
        var itemFields = clients ? """
            , item.client_name COLLATE "C" AS ClientName, item.identifier_type AS IdentifierType, item.identifier,
              item.is_former AS IsFormer, item.added_at AS AddedAt, item.deactivated_at AS DeactivatedAt, item.ceased_on AS CeasedOn
            """ : $$"""
            , item.exercise_id AS ExerciseId, item.published_at AS PublishedAt, item.publication_value AS PublicationValue,
              {{exercise}}.starts_on AS StartsOn, {{exercise}}.ends_on AS EndsOn, {{exercise}}.expense_band_euro AS ExpenseBandEuro
            """;
        var activityFields = activities ? """
            , item.activity_id AS ActivityId, item.subject, item.domains,
              filing.external_id AS ExerciseKey, filing.locator AS ExerciseLocator,
              exercise.published_at AS ExercisePublishedAt, exercise.publication_value AS ExercisePublicationValue
            """ : "";
        // The observation key and the historical client ID have the same escaped suffix for a registrant.
        var order = (legacy, view) switch
        {
            (true, "activities") => "EndsOn DESC, PublicationOrder DESC, ObservationKey",
            (true, "exercises") => "EndsOn DESC, ObservationKey",
            (true, "clients") => "ClientName, ObservationKey",
            _ => "ObservationId"
        };
        var publicationOrder = legacy && activities ? """
            , coalesce(to_char(item.published_at, 'YYYY-MM-DD"T"HH24:MI:SS'), item.publication_value) COLLATE "C" AS PublicationOrder
            """ : "";
        var actionDetails = activities ? """
            , (SELECT jsonb_agg(jsonb_build_object(
                    'locator', action.locator, 'types', action.types, 'decisionTypes', action.decision_types,
                    'publicOfficialCategories', action.public_official_categories, 'beneficiaries', action.beneficiaries
                ) ORDER BY action.ordinal)::text
                FROM ingestion.lobbying_action_detail AS action
                WHERE action.activity_observation_id = page.ObservationId) AS ActionsJson
            """ : "";
        var clientOrganization = clients ? ", relation.legal_unit_id AS ClientOrganizationId" : "";
        var clientJoin = clients ? """
            LEFT JOIN LATERAL (
                SELECT link.legal_unit_id FROM read_model.lobbying_client_relation AS link
                WHERE (link.client_observation_id, link.registrant_id) = (page.ObservationId, registrant.organization_id)
                LIMIT 1
            ) AS relation ON true
            """ : "";

        // Limit the rows for one visible registrant before fetching actions and documents.
        return $$"""
            SELECT identity.entity_id AS OrganizationId, identity.display_name AS OrganizationName, page.*,
                   document.id AS DocumentId, document.external_id AS DocumentKey, document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.version AS DocumentVersion, document.license, document.collected_at AS CollectedAt,
                   document.provider_updated_at AS UpdatedAt, document.sha256 AS DocumentSha256
                   {{actionDetails}}
                   {{clientOrganization}}
            FROM (SELECT @id::uuid AS id) AS requested
            CROSS JOIN LATERAL (
                WITH direct AS MATERIALIZED (
                    SELECT entry.entity_id, entry.kind, entry.display_name
                    FROM read_model.lobbying_registrant AS registrant
                    JOIN read_model.projected_identity AS entry ON entry.entity_id = registrant.organization_id
                    WHERE registrant.organization_id = requested.id
                )
                SELECT * FROM direct
                UNION ALL
                SELECT @FallbackId::uuid, @FallbackKind::text, @FallbackName::text
                WHERE @FallbackId::uuid IS NOT NULL AND NOT EXISTS (SELECT FROM direct)
            ) AS identity
            LEFT JOIN LATERAL (
                SELECT registrant.* FROM read_model.lobbying_registrant AS registrant
                WHERE registrant.organization_id = identity.entity_id LIMIT 1
            ) AS registrant ON true
            LEFT JOIN LATERAL (
                SELECT item.observation_id AS ObservationId, item.external_id COLLATE "C" AS ObservationKey,
                       item.source, item.revision, item.locator, item.assertion_kind AS AssertionKind,
                       item.observed_on AS ObservedOn, item.document_id AS BatchDocumentId
                       {{itemFields}}
                       {{activityFields}}
                       {{publicationOrder}}
                FROM {{itemTable}} AS item
                {{exerciseJoin}}
                WHERE item.organization_id = registrant.organization_id
                  AND (item.batch_id, item.organization_key) = (registrant.batch_id, registrant.organization_key)
                  AND item.observation_id > @after
                ORDER BY {{order}} LIMIT @limit OFFSET @skip
            ) AS page ON true
            {{clientJoin}}
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = page.ObservationId
            LEFT JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, page.BatchDocumentId)
            WHERE identity.kind = 'organization' AND (@legacy OR registrant.organization_id IS NOT NULL)
            ORDER BY {{order}}
            """;
    }

    private sealed class LobbyingRow
    {
        public Guid OrganizationId { get; set; }
        public string OrganizationName { get; set; } = "";
        public long? ObservationId { get; set; }
        public string ObservationKey { get; set; } = "";
        public string Source { get; set; } = "";
        public long Revision { get; set; }
        public string Locator { get; set; } = "";
        public string AssertionKind { get; set; } = "";
        public DateOnly? ObservedOn { get; set; }
        public long DocumentId { get; set; }
        public string DocumentKey { get; set; } = "";
        public string Producer { get; set; } = "";
        public string Document { get; set; } = "";
        public string DocumentUrl { get; set; } = "";
        public string DocumentVersion { get; set; } = "";
        public string DocumentSha256 { get; set; } = "";
        public string License { get; set; } = "";
        public DateTime CollectedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? ActivityId { get; set; }
        public long? ExerciseId { get; set; }
        public string? ExerciseKey { get; set; }
        public string? ExerciseLocator { get; set; }
        public string? Subject { get; set; }
        public string[]? Domains { get; set; }
        public string? ActionsJson { get; set; }
        public string? ExpenseBandEuro { get; set; }
        public DateTime? PublishedAt { get; set; }
        public string? PublicationValue { get; set; }
        public DateTime? ExercisePublishedAt { get; set; }
        public string? ExercisePublicationValue { get; set; }
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string ClientName { get; set; } = "";
        public string IdentifierType { get; set; } = "";
        public string Identifier { get; set; } = "";
        public bool? IsFormer { get; set; }
        public Guid? ClientOrganizationId { get; set; }
        public DateTime? AddedAt { get; set; }
        public DateTime? DeactivatedAt { get; set; }
        public DateOnly? CeasedOn { get; set; }

        private LobbyingActionDetails[] Actions => ActionsJson is { } json
            ? JsonSerializer.Deserialize<LobbyingActionDetails[]>(json, JsonSerializerOptions.Web) ?? []
            : [];

        public object CanonicalItem(string view)
        {
            var observationId = ObservationId?.ToString(CultureInfo.InvariantCulture);
            if (view == "clients")
                return new
                {
                    observationId,
                    name = ClientName,
                    IdentifierType,
                    Identifier,
                    IsFormer,
                    ClientOrganizationId,
                    AddedAt,
                    DeactivatedAt,
                    CeasedOn,
                    proof = Proof(ClientKind, ObservationKey, Locator, ObservedOn)
                };
            if (view == "exercises")
                return new
                {
                    observationId,
                    ExerciseId,
                    StartsOn,
                    EndsOn,
                    PublishedAt,
                    ExpenseBandEuro,
                    proof = Proof(ExerciseKind, ObservationKey, Locator, ObservedOn)
                };
            return new
            {
                observationId,
                ActivityId,
                ExerciseId,
                Subject,
                Domains,
                PublishedAt,
                StartsOn,
                EndsOn,
                ExpenseBandEuro,
                ExercisePublishedAt,
                actions = Actions,
                proof = Proof(ActivityKind, ObservationKey, Locator, ObservedOn),
                exerciseProof = Proof(ExerciseKind, ExerciseKey!, ExerciseLocator!,
                    ExercisePublishedAt is { } time ? DateOnly.FromDateTime(time) : null)
            };
        }

        private object Proof(string kind, string observationKey, string locator, DateOnly? observedOn) => new
        {
            observationKey,
            Source,
            Revision,
            locator,
            AssertionKind,
            observedOn,
            DocumentId,
            DocumentKey,
            Producer,
            Document,
            DocumentUrl,
            DocumentVersion,
            License,
            CollectedAt,
            UpdatedAt,
            otherReferences = Array.Empty<string>(),
            sourceReference = CanonicalReads.Reference(kind, Source, Revision, observationKey)
        };

        public object LegacyItem(string view)
        {
            if (view == "clients")
                return new
                {
                    id = LobbyingConnector.OrganizationId(IdentifierType, Identifier),
                    name = ClientName,
                    IdentifierType,
                    externalId = Identifier,
                    siren = LobbyingConnector.VerifiedSiren(IdentifierType, Identifier),
                    IsFormer,
                    ClientOrganizationId,
                    AddedAt,
                    DeactivatedAt,
                    CeasedOn,
                    sources = new[] { LegacySource(ClientKind, ObservationKey, Identifier, Locator, null) }
                };

            var activities = view == "activities";
            var exerciseId = ExerciseId?.ToString(CultureInfo.InvariantCulture);
            var exerciseKey = ExerciseKey ?? ObservationKey;
            var exercisePublication = LegacyPublication(activities ? ExercisePublishedAt : PublishedAt,
                activities ? ExercisePublicationValue : PublicationValue);
            var exercise = new
            {
                id = exerciseKey,
                externalId = ExerciseId,
                startsAt = StartsOn,
                endsAt = EndsOn,
                publishedAt = exercisePublication,
                ExpenseBandEuro,
                sources = new[] { LegacySource(ExerciseKind, exerciseKey, exerciseId, ExerciseLocator ?? Locator, exercisePublication) }
            };
            if (!activities)
                return exercise;

            var publishedAt = LegacyPublication(PublishedAt, PublicationValue);
            return new
            {
                id = ObservationKey,
                externalId = ActivityId,
                Subject,
                Domains,
                publishedAt,
                exercise,
                actions = Actions.OrderBy(action => action.Locator, StringComparer.Ordinal).Select(action => new
                {
                    action.Types,
                    action.PublicOfficialCategories,
                    action.DecisionTypes,
                    action.Beneficiaries,
                    sources = new[] { LegacySource(ActivityKind, ObservationKey, ActivityId, action.Locator, null) }
                }),
                sources = new[] { LegacySource(ActivityKind, ObservationKey, ActivityId, Locator, publishedAt) }
            };
        }

        private static string? LegacyPublication(DateTime? time, string? original) =>
            time?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) ?? original;

        private object LegacySource(string kind, string key, string? externalId, string locator, string? publishedAt) => new
        {
            id = $"{Source}:{DocumentSha256}",
            Producer,
            dataset = "Répertoire des représentants d’intérêts",
            externalId,
            url = DocumentUrl,
            title = Document,
            CollectedAt,
            publishedAt,
            filename = DocumentVersion.Split(':', 2)[0],
            License,
            imported = true,
            sha256 = DocumentSha256,
            connector = Source,
            locator,
            nature = "declaration",
            sourceReference = CanonicalReads.Reference(kind, Source, Revision, key)
        };
    }
}
