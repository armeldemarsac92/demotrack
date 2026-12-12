using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalReads(NpgsqlDataSource dataSource)
{
    public static void MapCanonicalReads(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/entities", async (string? kind, string? name, Guid? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (kind is not (null or "person" or "organization") || name?.Length > 120 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var items = await reads.EntitiesAsync(kind, name is null ? null : ObservationNames.Normalize(name),
                after, size + 1, token);
            return Results.Ok(Page(items, size, item => item.Id));
        });

        routes.MapGet("/entities/{id:guid}", async (Guid id, CanonicalReads reads, CancellationToken token) =>
        {
            var entity = await reads.EntityAsync(id, token);
            return entity is null ? Results.NotFound() : Results.Ok(entity);
        }).CacheOutput(CanonicalOutputCache.Policy);

        routes.MapGet("/entities/{id:guid}/positions", async (Guid id, long? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var items = await reads.PositionsAsync(id, after, size + 1, token);
            return Results.Ok(Page(items, size, item => item.EvidenceId));
        });

        routes.MapGet("/entities/{id:guid}/chronology", async (Guid id, string? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            string? start = null;
            string? observation = null;
            long? evidenceId = null;
            if (after is not null)
            {
                if (after.Length > 41 || after.Split('/') is not [var startValue, var observationValue, var rowId]
                    || !DateOnly.TryParseExact(startValue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || !DateOnly.TryParseExact(observationValue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || !long.TryParse(rowId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) || parsedId < 1)
                    return Results.BadRequest();
                start = startValue;
                observation = observationValue;
                evidenceId = parsedId;
            }
            if (limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            var items = await reads.PositionsAsync(id, evidenceId, size + 1, token, chronological: true, start, observation);
            if (items.Count == 0 && await reads.EntityAsync(id, token) is null)
                return Results.NotFound();
            return Results.Ok(new { items = items.Take(size), next = items.Count > size ? items[size - 1].ChronologyCursor : null });
        }).CacheOutput(CanonicalOutputCache.Policy);

        routes.MapGet("/entities/{id:guid}/collaborations", async (Guid id, long? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            var items = await reads.CollaborationsAsync(id, after, size + 1, token);
            return Results.Ok(Page(items, size, item => item.EvidenceId));
        });

        routes.MapGet("/entities/{id:guid}/relationships", async (Guid id, long? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var items = await reads.RelationshipsAsync(id, after, size + 1, token);
            return Results.Ok(Page(items, size, item => item.EvidenceId));
        }).CacheOutput(CanonicalOutputCache.Policy);

        routes.MapGet("/entities/{id:guid}/declarations", async (Guid id, long? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var items = await reads.DeclarationsAsync(id, after, size + 1, token);
            return Results.Ok(Page(items, size, item => item.EvidenceId));
        });

        routes.MapGet("/entities/{id:guid}/interests", async (Guid id, long? after, int? limit,
            CanonicalReads reads, HttpContext context, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            var rows = await reads.InterestsAsync(id, after, size + 1, token);
            if (rows.Count == 0)
                return Results.NotFound();

            var items = rows.Where(row => row.EvidenceId.HasValue).AsList();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(Page(items, size, row => row.EvidenceId.GetValueOrDefault()));
        });
    }

    private static object Page<T, TKey>(List<T> rows, int limit, Func<T, TKey> cursor) where TKey : struct =>
        new { items = rows.Take(limit), next = rows.Count > limit ? cursor(rows[limit - 1]) : (TKey?)null };

    private const string EntityScope = """
        WITH entity_scope AS (
            SELECT read_model.identity_anchor(entry.entity_id) AS canonical_id
            FROM read_model.identity AS entry
            WHERE entry.entity_id = @id
        )
        """;

    private const string EntityMembers = EntityScope + """
        , entity_members AS (
            SELECT canonical_id AS entity_id FROM entity_scope
            UNION
            SELECT link.alias_id
            FROM entity_scope
            JOIN read_model.identity_link AS link USING (canonical_id)
        )
        """;

    private const string IdentityState = """
        CASE WHEN identity.identity_state = 'provisional' THEN identity.identity_state
             WHEN EXISTS (SELECT FROM read_model.identity_link AS link WHERE link.canonical_id = identity.entity_id)
             THEN 'corroborated' ELSE identity.identity_state END AS IdentityState
        """;

    private const string BrowseEntities = """
        SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name,

        """ + IdentityState + """

        FROM read_model.identity AS identity
        WHERE NOT EXISTS (SELECT FROM read_model.identity_link WHERE alias_id = identity.entity_id)
          AND (@kind::text IS NULL OR identity.kind = @kind)
          AND (@after::uuid IS NULL OR identity.entity_id > @after)
        ORDER BY identity.entity_id LIMIT @limit
        """;

    private const string SearchEntities = """
        SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name,

        """ + IdentityState + """

        FROM (
            SELECT DISTINCT anchor.entity_id
            FROM read_model.identity AS entry
            CROSS JOIN LATERAL (SELECT read_model.identity_anchor(entry.entity_id) AS entity_id) AS anchor
            WHERE (@kind::text IS NULL OR entry.kind = @kind)
              AND entry.normalized_name LIKE @name || '%'
              AND (@after::uuid IS NULL OR anchor.entity_id > @after)
            ORDER BY anchor.entity_id LIMIT @limit
        ) AS matches
        JOIN read_model.identity AS identity USING (entity_id)
        ORDER BY identity.entity_id
        """;

    private async Task<List<EntitySummary>> EntitiesAsync(
        string? kind, string? name, Guid? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // A bounded page does not benefit from compiling every documentary identity branch.
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: cancellationToken));
        var rows = (await connection.QueryAsync<EntitySummary>(new CommandDefinition(
            string.IsNullOrEmpty(name) ? BrowseEntities : SearchEntities,
            new { kind, name, after, limit }, transaction, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    private async Task<EntityDetail?> EntityAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var legalUnit = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.identity WHERE id = @id AND source = 'entreprises')
            """, new { id }, commandTimeout: 2, cancellationToken: cancellationToken));
        if (legalUnit)
            return await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition(
                LegalUnitEntity, new { id }, commandTimeout: 2, cancellationToken: cancellationToken));

        return await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition(
            """
            SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name, identity.source,
                   identity.source_entity_id AS SourceId, identity.revision, evidence.assertion_kind AS AssertionKind,
                   evidence.external_id AS ObservationKey, evidence.source_record_id AS SourceRecordId,
                   evidence.locator, evidence.observed_on::text AS ObservedOn,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license, evidence.document_references AS OtherReferences,
                   CASE WHEN identity.source = 'hatvp' AND identity.kind = 'organization' AND role.observation_id IS NULL
                        THEN NULL ELSE evidence.kind END AS EvidenceKind,
                   CASE WHEN identity.source = 'assemblee' AND starts_with(identity.source_entity_id, 'assemblee:collaboration-person:')
                        THEN 'provisional'
                        WHEN read_model.identity_has_confirmed_alias(identity.entity_id)
                        THEN 'corroborated' ELSE 'source_identity' END AS IdentityState
            FROM read_model.resolve_graph_node(@id) AS visible
            JOIN read_model.projected_identity AS identity ON identity.entity_id = visible.entity_id
            LEFT JOIN LATERAL (
                SELECT candidate.observation_id
                FROM read_model.projected_position AS candidate
                CROSS JOIN LATERAL (
                    SELECT 1 FROM ingestion.public_observation WHERE id = candidate.observation_id LIMIT 1
                ) AS visible
                CROSS JOIN LATERAL read_model.resolve_graph_node(candidate.person_id) AS declarant
                WHERE identity.source = 'hatvp' AND identity.kind = 'organization'
                  AND candidate.organization_id = identity.entity_id AND candidate.source = identity.source
                  AND candidate.document_id = identity.document_id AND candidate.source_record_id = identity.source_record_id
                ORDER BY candidate.observation_id LIMIT 1
            ) AS role ON true
            CROSS JOIN LATERAL (
                SELECT * FROM ingestion.public_observation WHERE id = CASE
                    WHEN identity.kind = 'organization' AND identity.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
                    THEN read_model.biography_organization_proof(identity.observation_id)
                    ELSE coalesce(role.observation_id, identity.observation_id) END
                LIMIT 1
            ) AS evidence
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = evidence.id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, identity.document_id)
            """, new { id }, commandTimeout: 2, cancellationToken: cancellationToken));
    }

    private const string LegalUnitEntity = """
        WITH candidate AS MATERIALIZED (
            SELECT * FROM read_model.projected_identity
            WHERE entity_id = @id AND source = 'entreprises' AND read_model.search_identity_is_current(entity_id)
        ), approved AS MATERIALIZED (
            SELECT * FROM candidate
            WHERE EXISTS (
                SELECT FROM read_model.legal_unit_status AS status
                WHERE status.siren = right(candidate.source_entity_id, 9) AND status.outcome = 'checked'
            ) AND ingestion.legal_unit_has_public_attestation(right(candidate.source_entity_id, 9))
        )
        SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name, identity.source,
               identity.source_entity_id AS SourceId, identity.revision, evidence.assertion_kind AS AssertionKind,
               evidence.external_id AS ObservationKey, evidence.source_record_id AS SourceRecordId,
               evidence.locator, evidence.observed_on::text AS ObservedOn,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.license, evidence.document_references AS OtherReferences,
               evidence.kind AS EvidenceKind,
               'source_identity' AS IdentityState
        FROM approved AS identity
        JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = identity.observation_id LIMIT 1
        ) AS evidence ON true
        JOIN ingestion.document AS document ON document.id = identity.document_id
        """;

    internal const string PositionEvidenceFields = """
        SELECT position.observation_id AS EvidenceId, position.person_id AS PersonId,
               coalesce(canonical_organization.entity_id, position.organization_id) AS OrganizationId,
               position.title, position.position_kind AS PositionKind,
               position.temporal_status AS TemporalStatus, position.observed_on::text AS ObservedOn,
               original.affiliation_hearing_on::text AS AffiliationHearingOn,
               original.source_published_on::text AS PublishedOn,
               CASE position.effective_from_precision
                   WHEN 'year' THEN to_char(position.effective_from, 'YYYY')
                   WHEN 'month' THEN to_char(position.effective_from, 'YYYY-MM')
                   WHEN 'second' THEN position.effective_from::text || 'T' || right(original.effective_from_raw, 8)
                   ELSE position.effective_from::text END AS EffectiveFrom,
               CASE position.effective_to_precision
                   WHEN 'year' THEN to_char(position.effective_to, 'YYYY')
                   WHEN 'month' THEN to_char(position.effective_to, 'YYYY-MM')
                   WHEN 'second' THEN position.effective_to::text || 'T' || right(original.effective_to_raw, 8)
                   ELSE position.effective_to::text END AS EffectiveTo,
               position.effective_from_precision AS EffectiveFromPrecision,
               position.effective_to_precision AS EffectiveToPrecision,
               position.temporal_conflict AS TemporalConflict, position.declared_retained AS DeclaredRetained,
               position.source, position.revision, position.assertion_kind AS AssertionKind, position.external_id AS ObservationKey,
               position.locator,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.license, position.document_references AS OtherReferences,
               person.display_name AS PersonName,
               coalesce(position.employer_person_id, declared_employment.employer_person_id) AS EmployerPersonId,
               coalesce(position.employer_position_observation_id, declared_employment.employer_position_observation_id)
                   AS EmployerPositionEvidenceId,
               coalesce(canonical_organization.display_name, organization.display_name) AS OrganizationName,
               employer.display_name AS EmployerPersonName,
               CASE WHEN canonical_organization.entity_id IS NOT NULL THEN organization.display_name END AS SourceOrganizationName
        """;

    internal const string PositionEvidenceJoins = """
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = position.observation_id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, position.document_id)
        JOIN ingestion.position_observation AS original ON original.observation_id = position.observation_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
        LEFT JOIN read_model.projected_identity AS organization ON organization.entity_id = position.organization_id
        LEFT JOIN read_model.projected_identity AS canonical_organization
            ON canonical_organization.entity_id = read_model.equivalent_organization_anchor(position.organization_id)
        LEFT JOIN LATERAL read_model.declared_parliamentary_employer_at(
            CASE WHEN position.source = 'hatvp' AND (position.employer_person_id IS NULL
                  OR position.employer_position_observation_id IS NULL) THEN position.observation_id END
        ) AS declared_employment ON true
        LEFT JOIN read_model.projected_identity AS employer
            ON employer.entity_id = coalesce(position.employer_person_id, declared_employment.employer_person_id)
        """;

    private async Task<List<PositionDetail>> PositionsAsync(Guid id, long? after, int limit, CancellationToken cancellationToken,
        bool chronological = false, string? start = null, string? observation = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        // A single profile does not benefit from compiling all the documentary view branches.
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: cancellationToken));
        var members = (await connection.QueryAsync<PositionMember>(new CommandDefinition("""
            WITH root AS MATERIALIZED (
                SELECT * FROM read_model.resolve_graph_node(coalesce(read_model.equivalent_organization_anchor(@id), @id))
            )
            SELECT member.entity_id AS MemberId, root.entity_id AS CanonicalId, root.kind
            FROM root CROSS JOIN LATERAL read_model.graph_members(root.entity_id) AS member(entity_id)
            UNION
            SELECT member.entity_id, root.entity_id, root.kind
            FROM root CROSS JOIN LATERAL read_model.equivalent_organization_members(
                CASE WHEN root.kind = 'organization' THEN root.entity_id END
            ) AS member(entity_id)
            UNION
            SELECT member.entity_id, root.entity_id, root.kind
            FROM root CROSS JOIN LATERAL read_model.legal_unit_graph_registrant(
                CASE WHEN root.kind = 'organization' THEN root.entity_id END
            ) AS member(entity_id)
            WHERE member.entity_id IS NOT NULL
            UNION
            SELECT member.entity_id, root.entity_id, root.kind
            FROM root CROSS JOIN LATERAL read_model.lobbying_graph_legal_unit(
                CASE WHEN root.kind = 'organization' THEN root.entity_id END
            ) AS member(entity_id)
            WHERE member.entity_id IS NOT NULL
            """, new { id }, transaction, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
        if (members.Count == 0)
            return [];

        var root = members[0];
        const string startDate = "coalesce(visible.effective_from, DATE '0001-01-01')";
        const string observedDate = "coalesce(visible.observed_on, DATE '0001-01-01')";
        // Keep the cursor floor as text until PostgreSQL casts it. Npgsql maps DateOnly.MinValue to infinity.
        var afterFilter = chronological
            ? $"(@after::bigint IS NULL OR ({startDate}, {observedDate}, visible.observation_id) < (@start::text::date, @observation::text::date, @after::bigint))"
            : "candidate.observation_id > coalesce(@after::bigint, 0)";
        var candidateOrder = chronological ? $"{startDate} DESC, {observedDate} DESC, visible.observation_id DESC" : "candidate.observation_id";
        const string directMembership = "(candidate.person_id = member.entity_id OR candidate.organization_id = member.entity_id)";
        // The dates used by the public position come from these same two
        // observations. Sort the candidates first, then check visibility as
        // the page is filled instead of checking every older proof up front.
        var directCandidates = chronological
            ? """
              (
                  SELECT projected.*, coalesce(detail.effective_from, DATE '0001-01-01') AS cursor_start,
                         coalesce(observation.observed_on, DATE '0001-01-01') AS cursor_observation
                  FROM read_model.projected_position AS projected
                  JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
                  JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
                  WHERE (projected.person_id = member.entity_id OR projected.organization_id = member.entity_id)
                    AND (@after::bigint IS NULL OR (coalesce(detail.effective_from, DATE '0001-01-01'),
                        coalesce(observation.observed_on, DATE '0001-01-01'), projected.observation_id) <
                        (@start::text::date, @observation::text::date, @after::bigint))
                  ORDER BY cursor_start DESC, cursor_observation DESC, projected.observation_id DESC
                  OFFSET 0
              )
              """
            : "read_model.projected_position";
        var directFilter = chronological ? "true" : $"{directMembership} AND {afterFilter}";
        var directOrder = chronological
            ? "candidate.cursor_start DESC, candidate.cursor_observation DESC, candidate.observation_id DESC"
            : candidateOrder;
        var mandateAfterFilter = chronological ? afterFilter : "mandate.position_observation_id > coalesce(@after::bigint, 0)";
        var mandateOrder = chronological ? candidateOrder : "mandate.position_observation_id";
        var resultOrder = chronological
            ? "coalesce(position.effective_from, DATE '0001-01-01') DESC, coalesce(position.observed_on, DATE '0001-01-01') DESC, position.observation_id DESC"
            : "position.observation_id";
        const string cursorProjection = """
            , to_char(coalesce(position.effective_from, DATE '0001-01-01'), 'YYYY-MM-DD') || '/' ||
              to_char(coalesce(position.observed_on, DATE '0001-01-01'), 'YYYY-MM-DD') || '/' || position.observation_id AS ChronologyCursor
            """;
        var command = new CommandDefinition(
            PositionEvidenceFields + (chronological ? cursorProjection : "") + "\n" + $$"""
            FROM (
                SELECT position.* FROM (
                    SELECT DISTINCT ON (evidence.observation_id) evidence.*
                    FROM (
                        SELECT direct.*
                        FROM unnest(@memberIds::uuid[]) AS member(entity_id)
                        JOIN LATERAL (
                            SELECT visible.*
                            FROM {{directCandidates}} AS candidate
                            JOIN LATERAL (
                                SELECT *
                                FROM read_model.position
                                WHERE observation_id = candidate.observation_id
                                  AND person_id = candidate.person_id AND organization_id IS NOT DISTINCT FROM candidate.organization_id
                                LIMIT 1
                            ) AS visible ON true
                            WHERE {{directFilter}}
                              AND CASE WHEN candidate.source IN ('lobbying', 'documented-transitions')
                                          AND candidate.person_id = member.entity_id
                                  THEN NOT read_model.is_redundant_documented_position(
                                      @CanonicalId, candidate.person_id, candidate.observation_id)
                                  ELSE true END
                              AND CASE WHEN @Kind = 'person' AND candidate.person_id = member.entity_id
                                            AND visible.position_kind IN ('ministerial_cabinet', 'elected_mandate')
                                  THEN NOT EXISTS (
                                      SELECT FROM read_model.current_position_corroboration(
                                          candidate.observation_id, visible.position_kind) AS fact
                                      WHERE fact.representative_observation_id <> candidate.observation_id
                                  )
                                  ELSE true END
                              AND CASE WHEN @Kind = 'organization' AND visible.position_kind = 'elected_mandate'
                                  THEN NOT EXISTS (
                                      SELECT FROM read_model.current_dated_official_position_fact AS fact
                                      WHERE fact.supporting_observation_id = candidate.observation_id
                                        AND fact.organization_anchor_id = ANY(@memberIds::uuid[])
                                  )
                                  ELSE true END
                            ORDER BY {{directOrder}} LIMIT @limit
                        ) AS direct ON true

                        UNION ALL

                        SELECT bound.*
                        FROM unnest(@memberIds::uuid[]) AS member(entity_id)
                        JOIN LATERAL (
                            SELECT visible.*
                            FROM read_model.corporate_mandate_organization AS mandate
                            JOIN read_model.projected_position AS candidate
                                ON (candidate.observation_id, candidate.external_id) = (mandate.position_observation_id, mandate.position_key)
                            JOIN LATERAL (
                                SELECT *
                                FROM read_model.position
                                WHERE observation_id = candidate.observation_id
                                  AND person_id = candidate.person_id AND organization_id IS NOT DISTINCT FROM candidate.organization_id
                                LIMIT 1
                            ) AS visible ON true
                            WHERE @Kind = 'organization' AND mandate.legal_unit_id = member.entity_id
                              AND {{mandateAfterFilter}}
                            ORDER BY {{mandateOrder}} LIMIT @limit
                        ) AS bound ON true
                    ) AS evidence
                    ORDER BY evidence.observation_id
                ) AS position
                ORDER BY {{resultOrder}} LIMIT @limit
            ) AS position
            """ + "\n" + PositionEvidenceJoins + "\nORDER BY " + resultOrder,
            new { memberIds = members.Select(member => member.MemberId).ToArray(), root.CanonicalId, root.Kind, after, limit, start, observation },
            transaction, commandTimeout: 2, cancellationToken: cancellationToken);
        var rows = chronological
            ? await connection.QueryAsync<PositionDetail, string, PositionDetail>(command,
                (position, cursor) => position with { ChronologyCursor = cursor }, splitOn: "ChronologyCursor")
            : await connection.QueryAsync<PositionDetail>(command);
        var positions = rows.AsList();
        await CanonicalPositionFactReads.AttachAsync(connection, transaction, positions, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await CanonicalHatvpMunicipalReads.AttachAsync(connection, positions, cancellationToken);
        return positions;
    }

    private async Task<List<CollaborationDetail>> CollaborationsAsync(
        Guid id, long? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<CollaborationDetail>(new CommandDefinition("""
            WITH employers AS (
                SELECT actor.entity_id
                FROM read_model.projected_identity AS actor
                CROSS JOIN LATERAL (
                    SELECT 1 FROM ingestion.public_observation WHERE id = actor.observation_id LIMIT 1
                ) AS proof
                WHERE actor.entity_id = @id AND actor.source = 'assemblee' AND actor.kind = 'person'
                  AND starts_with(actor.source_entity_id, 'assemblee:person:PA')
                UNION
                SELECT link.canonical_id
                FROM read_model.identity_link AS link
                WHERE link.alias_id = @id AND link.method = 'exact_provider_id'
            ), roles AS MATERIALIZED (
                SELECT DISTINCT ON (visible.observation_id) visible.*
                FROM employers AS member
                CROSS JOIN LATERAL (
                    SELECT proof.*
                    FROM read_model.projected_position AS candidate
                    CROSS JOIN LATERAL (
                        SELECT * FROM ingestion.public_parliamentary_collaboration
                        WHERE observation_id = candidate.observation_id LIMIT 1
                    ) AS proof
                    WHERE candidate.employer_person_id = member.entity_id
                      AND candidate.observation_id > coalesce(@after::bigint, 0)
                    ORDER BY candidate.observation_id LIMIT @limit
                ) AS visible
                ORDER BY visible.observation_id LIMIT @limit
            )
            SELECT role.observation_id AS EvidenceId, role.person_id AS PersonId,
                   person.display_name AS PersonName, role.employer_person_id AS EmployerPersonId,
                   detail.organization_id AS OrganizationId, role.employer_position_observation_id AS EmployerPositionEvidenceId,
                   position.position_kind AS PositionKind, position.temporal_status AS TemporalStatus,
                   proof.observed_on AS ObservedOn, position.effective_from AS EffectiveFrom, position.effective_to AS EffectiveTo,
                   role.source, role.revision, proof.external_id AS ObservationKey, proof.locator,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license
            FROM roles AS role
            JOIN read_model.projected_position AS detail ON detail.observation_id = role.observation_id
            JOIN read_model.projected_identity AS person ON person.entity_id = role.person_id
            JOIN ingestion.position_observation AS position ON position.observation_id = role.observation_id
            JOIN ingestion.observation AS proof ON proof.id = role.observation_id
            JOIN ingestion.document AS document ON document.id = role.document_id
            ORDER BY role.observation_id
            """, new { id, after, limit }, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
    }

    private async Task<List<RelationshipDetail>> RelationshipsAsync(
        Guid id, long? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<RelationshipDetail>(new CommandDefinition(
            """
            WITH entity_members AS MATERIALIZED (
                SELECT member.entity_id FROM read_model.resolve_graph_node(@id) AS root
                CROSS JOIN LATERAL read_model.graph_members(root.entity_id) AS member(entity_id)
            )

            SELECT relationship.observation_id AS EvidenceId, relationship.subject_id AS SubjectId,
                   relationship.object_id AS ObjectId, relationship.relationship_type AS RelationshipType,
                   relationship.observed_on::text AS ObservedOn, relationship.source,
                   relationship.assertion_kind AS AssertionKind, relationship.external_id AS ObservationKey,
                   relationship.locator, document.producer,
                   document.title AS Document, document.url AS DocumentUrl, document.external_id AS DocumentKey,
                   document.version AS DocumentVersion, document.sha256 AS DocumentSha256, document.license, relationship.document_references AS OtherReferences
            FROM (
                SELECT DISTINCT ON (evidence.observation_id) evidence.*
                FROM entity_members AS member
                JOIN LATERAL (
                    SELECT visible.*
                    FROM read_model.projected_relationship AS candidate
                    JOIN LATERAL (
                        SELECT *
                        FROM read_model.relationship
                        WHERE observation_id = candidate.observation_id
                          AND subject_id = candidate.subject_id AND object_id = candidate.object_id
                        LIMIT 1
                    ) AS visible ON true
                    WHERE (candidate.subject_id = member.entity_id OR candidate.object_id = member.entity_id)
                      AND candidate.observation_id > coalesce(@after::bigint, 0)
                    ORDER BY candidate.observation_id LIMIT @limit
                ) AS evidence ON true
                ORDER BY evidence.observation_id LIMIT @limit
            ) AS relationship
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = relationship.observation_id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, relationship.document_id)
            ORDER BY relationship.observation_id
            """, new { id, after, limit }, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
    }

    private sealed record EntitySummary(Guid Id, string Kind, string Name, string IdentityState);
    private sealed record EntityDetail(Guid Id, string Kind, string Name, string Source, string SourceId, long Revision,
        string AssertionKind, string ObservationKey, string SourceRecordId, string Locator, string? ObservedOn,
        string Producer, string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        string License, Array OtherReferences, string? EvidenceKind, string IdentityState);
    private async Task<List<DeclarationDetail>> DeclarationsAsync(
        Guid id, long? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<DeclarationDetail>(new CommandDefinition(
            EntityMembers + """

            SELECT declaration.observation_id AS EvidenceId, declaration.person_id AS PersonId,
                   declaration.source, declaration.provider_id AS ProviderId, declaration.provider_version AS ProviderVersion,
                   declaration.declaration_kind AS DeclarationKind, declaration.filed_value AS FiledOn,
                   declaration.filed_precision AS FiledPrecision, declaration.external_id AS ObservationKey,
                   declaration.locator, document.url AS DocumentUrl, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license
            FROM entity_members AS member
            JOIN LATERAL (
                SELECT visible.*
                FROM knowledge.declaration AS candidate
                JOIN LATERAL (
                    SELECT * FROM read_model.declaration
                    WHERE observation_id = candidate.observation_id AND person_id = candidate.person_id LIMIT 1
                ) AS visible ON true
                WHERE candidate.person_id = member.entity_id AND candidate.observation_id > coalesce(@after::bigint, 0)
                ORDER BY candidate.observation_id LIMIT @limit
            ) AS declaration ON true
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = declaration.observation_id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, declaration.document_id)
            ORDER BY declaration.observation_id LIMIT @limit
            """, new { id, after, limit }, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
    }

    private async Task<List<InterestDetail>> InterestsAsync(Guid id, long? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: cancellationToken));
        var rows = (await connection.QueryAsync<InterestDetail>(new CommandDefinition("""
            WITH root AS MATERIALIZED (
                SELECT entity_id FROM read_model.resolve_graph_node(@id) WHERE kind = 'person'
            ), interests AS MATERIALIZED (
                SELECT visible.*
                FROM root
                CROSS JOIN LATERAL read_model.graph_members(root.entity_id) AS member(entity_id)
                JOIN LATERAL (
                    SELECT interest.*
                    FROM knowledge.declaration AS filing
                    JOIN knowledge.interest AS candidate ON candidate.declaration_observation_id = filing.observation_id
                    JOIN LATERAL (
                        SELECT * FROM read_model.interest
                        WHERE observation_id = candidate.observation_id AND person_id = filing.person_id LIMIT 1
                    ) AS interest ON true
                    WHERE filing.person_id = member.entity_id AND candidate.observation_id > coalesce(@after::bigint, 0)
                    ORDER BY candidate.observation_id LIMIT @limit
                ) AS visible ON true
                ORDER BY visible.observation_id LIMIT @limit
            )
            SELECT interests.observation_id AS EvidenceId, interests.issuer_name AS Title, interests.interest_kind AS InterestKind,
                   interests.source, interests.revision, observation.external_id AS ObservationKey,
                   observation.locator, observation.assertion_kind AS AssertionKind,
                   document.title AS Document, document.url AS DocumentUrl, document.version AS DocumentVersion,
                   document.producer, document.license, observation.document_references AS OtherReferences,
                   interests.filed_value AS FiledValue, interests.filed_precision AS FiledPrecision,
                   interests.capital_percentage::text AS CapitalPercentage, interests.share_count::text AS ShareCount,
                   interests.valuation_euro::text AS ValuationEuro, official.url AS DeclarationUrl
            FROM root
            LEFT JOIN interests ON true
            LEFT JOIN ingestion.observation AS observation ON observation.id = interests.observation_id
            LEFT JOIN ingestion.document AS document ON document.id = interests.document_id
            LEFT JOIN LATERAL (
                SELECT min(candidate.dossier_url) AS url
                FROM (
                    SELECT DISTINCT proof.dossier_url
                    FROM ingestion.active_hatvp_parliament_xml_proof AS proof
                    WHERE (proof.declaration_id, proof.declaration_version) = (interests.provider_id, interests.provider_version)
                    LIMIT 2
                ) AS candidate
                HAVING count(*) = 1
            ) AS official ON interests.source = 'hatvp'
            ORDER BY interests.observation_id
            """, new { id, after, limit }, transaction, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    internal sealed record PositionDetail(long EvidenceId, Guid PersonId, Guid? OrganizationId, string Title,
        string PositionKind, string TemporalStatus, string? ObservedOn, string? AffiliationHearingOn,
        string? PublishedOn, string? EffectiveFrom, string? EffectiveTo,
        string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict, bool? DeclaredRetained,
        string Source, long Revision, string AssertionKind, string ObservationKey, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences, string PersonName, Guid? EmployerPersonId, long? EmployerPositionEvidenceId,
        string? OrganizationName, string? EmployerPersonName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceOrganizationName)
    {
        public long? FactId { get; init; }
        public CanonicalPositionFactReads.Evidence[]? FactEvidence { get; init; }
        public string? Sector { get; init; }
        public CanonicalBodaccReads.NoticeProof[]? SectorEvidence { get; init; }
        public CorporateMandateOrganization? CorporateMandateOrganization { get; init; }
        public CanonicalHatvpMunicipalReads.MunicipalMandate? MunicipalMandate { get; init; }
        public string? ChronologyCursor { get; init; }
    }
    internal sealed record CorporateMandateOrganization(Guid LegalUnitId, string Name, string Siren);
    private sealed record PositionMember(Guid MemberId, Guid CanonicalId, string Kind);
    private sealed record CollaborationDetail(long EvidenceId, Guid PersonId, string PersonName, Guid EmployerPersonId,
        Guid OrganizationId, long EmployerPositionEvidenceId, string PositionKind, string TemporalStatus,
        DateOnly? ObservedOn, DateOnly? EffectiveFrom, DateOnly? EffectiveTo, string Source, long Revision,
        string ObservationKey, string Locator, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, string License);
    private sealed record DeclarationDetail(long EvidenceId, Guid PersonId, string Source, string ProviderId,
        string ProviderVersion, string DeclarationKind, string? FiledOn, string? FiledPrecision, string ObservationKey,
        string Locator, string DocumentUrl, string DocumentVersion, string DocumentSha256, string License);
    private sealed record InterestDetail(long? EvidenceId, string Title, string InterestKind, string Source, long? Revision,
        string ObservationKey, string Locator, string AssertionKind, string Document, string DocumentUrl, string DocumentVersion,
        string Producer, string License, Array OtherReferences, string? FiledValue, string? FiledPrecision,
        string? CapitalPercentage, string? ShareCount, string? ValuationEuro, string? DeclarationUrl);
    private sealed record RelationshipDetail(long EvidenceId, Guid SubjectId, Guid ObjectId, string RelationshipType,
        string? ObservedOn, string Source, string AssertionKind, string ObservationKey, string Locator, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences);
}
