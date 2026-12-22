using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using static Demotrack.Canonical.Knowledge.ObservationReference;
using static Demotrack.Canonical.Knowledge.PositionEmployers;
using static Demotrack.Canonical.Knowledge.PositionPublication;

namespace Demotrack.Canonical;

internal sealed record Hearing(string? On);

internal sealed partial class CanonicalReads(NpgsqlDataSource canonicalDataSource)
{
    private readonly NpgsqlDataSource dataSource = canonicalDataSource;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int PositionPageSize = 25;
    private const string OfficialHolderProofKind = "official_holder_attestation";

    public static void MapCanonicalReads(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        CanonicalSourceDocuments.Map(app);
        CanonicalIdentityReads.Map(app, routes);
        CanonicalParliamentReads.Map(app, routes);
        CanonicalAssemblyCollaborations.Map(app, routes);
        CanonicalGraph.Map(routes);
        CanonicalLobbyingReads.Map(app, routes);
        CanonicalSearch.Map(app, routes);
        CanonicalSharedEmployers.Map(app, routes);
        DecisionEndpoints.Map(app, routes);
        MapProfiles(app);
        CanonicalProcurementReads.Map(app, routes);
        CanonicalPreventionReads.Map(app, routes);
        MapBodaccReads(routes);
        routes.MapGet("/search/organization", SearchOrganizationAsync);

        routes.MapGet("/directory", (string? kind, string? view, string? source, string? after, string? limit,
            string? page, CanonicalReads reads, CancellationToken token) =>
            CanonicalDirectoryReads.ReadAsync(reads.dataSource, kind, view, source, after, limit, page, token));

        routes.MapGet("/entities", (string? kind, string? name, Guid? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
            CanonicalDirectoryReads.EntitiesAsync(reads.dataSource, kind, name, after, limit, token));

        routes.MapGet("/entities/{id:guid}/name-matches", CanonicalDirectoryReads.NameMatchesAsync);

        routes.MapGet("/entities/resolve", async (string? kind, string? sourceId, CanonicalReads reads, CancellationToken token) =>
        {
            if (kind is not ("person" or "organization") || sourceId is not { Length: > 0 and <= 2048 } || sourceId.Contains('\0'))
                return Results.BadRequest();

            var id = await reads.ResolveAsync(kind, sourceId, token);
            return id is null ? Results.NotFound() : Results.Ok(new { id });
        });

        routes.MapGet("/entities/{id:guid}", async (Guid id, bool? observed, CanonicalReads reads, CancellationToken token) =>
        {
            var entity = await reads.EntityAsync(id, token, observed == true);
            return entity is null ? Results.NotFound() : Results.Ok(entity);
        });

        routes.MapGet("/legal-units/{siren}", async (string siren, CanonicalReads reads, CancellationToken token) =>
        {
            if (!EntrepriseConnector.IsSiren(siren))
                return Results.BadRequest();

            var match = await reads.LegalUnitAsync(null, siren, token);
            return match is null ? Results.NotFound() : Results.Ok(match.LegalUnit);
        });

        routes.MapGet("/entities/{id:guid}/legal-unit", async (Guid id, CanonicalReads reads, CancellationToken token) =>
        {
            var match = await reads.LegalUnitAsync(id, null, token);
            return match is null ? Results.NotFound() : Results.Ok(match);
        });

        routes.MapGet("/entities/{id:guid}/positions", async (Guid id, long? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            return await reads.PositionsAsync(id, after ?? 0, limit ?? PositionPageSize, token);
        });

        routes.MapGet("/entities/{id:guid}/chronology", async (Guid id, string? after, int? limit, int? page,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (limit is < 1 or > 100 || page is < 1 or > 2000 || (after is not null && page is not null))
                return Results.BadRequest();

            long key = 0;
            string? start = null, observed = null;
            if (after is not null)
            {
                if (after.Length > 41 || after.Split('/') is not [var date, var on, var row] ||
                    !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    !DateOnly.TryParseExact(on, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    !PositiveNumber(row, out key))
                    return Results.BadRequest();

                start = date;
                observed = on;
            }
            var size = limit ?? PositionPageSize;
            return await reads.PositionsAsync(id, key, size, token, true, start, observed, ((page ?? 1) - 1) * size);
        });

        routes.MapGet("/entities/{id:guid}/relationships", async (Guid id, long? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var (items, next) = await reads.RelationshipsAsync(id, after ?? 0, limit ?? 25, token);
            return Results.Ok(new { items, next });
        });

        routes.MapGet("/entities/{id:guid}/declarations", async (Guid id, long? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            var rows = await reads.DeclarationsAsync(id, after ?? 0, size + 1, token);
            return Results.Ok(new { items = rows.Take(size), next = rows.Count > size ? rows[size - 1].EvidenceId : (long?)null });
        });

        routes.MapGet("/entities/{id:guid}/interests", async (Guid id, long? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            var rows = await reads.InterestsAsync(id, after ?? 0, size + 1, token);
            if (rows.Count == 0)
                return Results.NotFound();

            var items = rows[0].EvidenceId.HasValue ? rows.Take(size) : [];
            return Results.Ok(new { items, next = rows.Count > size ? rows[size - 1].EvidenceId : null });
        });

        routes.MapGet("/sources/{id}", async (string id, CanonicalReads reads, CancellationToken token) =>
        {
            var reference = ParseReference(id);
            if (reference is null)
                return Results.NotFound();

            var evidence = await reads.EvidenceAsync(reference, token);
            return evidence is null ? Results.NotFound() : Results.Ok(new
            {
                id,
                evidence.Title,
                evidence.Producer,
                dataset = reference.Source,
                evidence.ExternalId,
                evidence.Sha256,
                reference.ObservationKey,
                evidence.Url,
                evidence.Version,
                evidence.License,
                evidence.CollectedAt,
                evidence.PublishedAt,
                evidence.UpdatedAt,
                evidence.ObservedAt,
                evidence.Locator,
                locators = evidence.Locators ?? (evidence.ContextLocator is { Length: > 0 } contextLocator && contextLocator != evidence.Locator
                    ? new[] { contextLocator, evidence.Locator } : null),
                evidence.Excerpt,
                evidence.ContextExcerpt,
                evidence.AuthorityExcerpt,
                evidence.SignatureExcerpt,
                evidence.FiledAt,
                evidence.DeclarationId,
                evidence.DeclarationVersion,
                evidence.DeclaredRetained,
                evidence.DeclaredStartDate,
                evidence.DeclaredEndDate,
                evidence.DeclaredStartDateRaw,
                evidence.DeclaredEndDateRaw,
                evidence.DeclaredStartDatePrecision,
                evidence.DeclaredEndDatePrecision,
                evidence.DeclaredDateConflict,
                evidence.FiledPrecision,
                evidence.IsDeclaredPosition,
                evidence.IsDeclarationReading,
                declarationReference = DeclarationProofReference("declaration", reference.Source,
                    evidence.DeclarationRevision, evidence.DeclarationKey),
                originalSourceReference = DeclarationProofReference("position", reference.Source,
                    evidence.DeclarationRevision, evidence.OriginalPositionKey),
                evidence.ElectedAt,
                evidence.SourceStatus,
                evidence.MandatePeriod,
                evidence.FunctionPeriod,
                evidence.CorrectionHistory,
                evidence.Closure,
                evidence.DepositType,
                publicReference = true,
                filename = reference.Kind == "public_contract" && evidence.Title.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? evidence.Title : (evidence.ExternalId.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                        evidence.ExternalId.EndsWith(".rdf", StringComparison.OrdinalIgnoreCase)) &&
                        evidence.Version.EndsWith(evidence.ExternalId, StringComparison.Ordinal) ? evidence.ExternalId : null,
                recordUrl = evidence.RecordUrl,
                references = reference.Kind == OfficialHolderProofKind
                    ? evidence.References.Cast<string>().Where(link => link != evidence.RecordUrl && link != evidence.Url).ToArray()
                    : evidence.RecordUrl is null ? evidence.References : Array.Empty<string>(),
                nature = reference.Kind == "public_contract" ? "procurement-record" :
                    reference.Kind == OfficialHolderProofKind ? "official-act" :
                    reference.Kind is "ballot" or "vote" or "amendment" or "amendment-author"
                    || (reference.Kind == CanonicalDeclaredCollaborations.ProofKind && evidence.AssertionKind == "official_record")
                    ? "parliamentary-record" : EvidenceNature(evidence.AssertionKind)
            });
        });
    }

    internal static string EvidenceNature(string kind) => kind switch
    {
        "official_record" => "administrative",
        "official_decision" => "official-act",
        "declaration" => "declaration",
        _ => "observation"
    };

    private const string SupportedOrganization = "organization-via-";

    private static ProofReference? ParseReference(string id)
    {
        if (id.Length > 2200 || id.Split(':') is not ["pg1", var kind, var source, var version, var key]
            || !IsSourceKey(source) || !PositiveNumber(version, out var revision)
            || key.Length is < 1 or > MaxEncodedKeyLength || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            return null;

        long? edgeId = null, supportId = null;
        if (kind.StartsWith("edge-", StringComparison.Ordinal) && PositiveNumber(kind[5..], out var edge))
            edgeId = edge;
        else if (kind.StartsWith(SupportedOrganization, StringComparison.Ordinal) &&
                 PositiveNumber(kind[SupportedOrganization.Length..], out var support))
        {
            kind = "organization";
            supportId = support;
        }
        else if (kind is not ("position" or "organization" or "person" or "relationship" or "entity" or "decision" or "institutional_attachment" or
            "declaration" or "interest" or "ballot" or "vote" or "amendment" or "amendment-author" or
            "lobbying_exercise" or "lobbying_activity" or "lobbying_client" or "public_contract" or OfficialHolderProofKind or
            CanonicalDeclaredCollaborations.ProofKind))
            return null;

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(key);
            if (WebEncoders.Base64UrlEncode(bytes) != key)
                return null;

            var observationKey = StrictUtf8.GetString(bytes);
            return observationKey.Contains('\0') ? null : new ProofReference(kind, source, revision, observationKey, edgeId, supportId);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool PositiveNumber(string value, out long number) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && value[0] != '0';

    internal async Task<Guid?> ResolveAsync(string kind, string sourceId, CancellationToken token)
    {
        var prefix = $"canonical:{kind}:";
        var key = sourceId.StartsWith(prefix, StringComparison.Ordinal) ? sourceId[prefix.Length..] : sourceId;
        if (kind == "organization")
        {
            await using var connection = await dataSource.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
            var ids = (await connection.QueryAsync<Guid>(new CommandDefinition("""
                SELECT id FROM knowledge.identity WHERE source_entity_id = @key AND kind = 'organization'
                """, new { key }, transaction, cancellationToken: token))).ToArray();
            var roots = (await new GraphIdentityReads(connection, transaction, token).ResolveAsync(ids))
                .Values.Select(node => node.Id).Distinct().ToArray();
            return roots.Length == 1 ? roots[0] : null;
        }
        return (await CanonicalDirectoryReads.ReadRowsAsync<Guid?>(dataSource, """
            SELECT (array_agg(DISTINCT coalesce(target.entity_id, historical.entity_id)))[1]
            FROM knowledge.identity AS registered
            LEFT JOIN LATERAL read_model.resolve_public_graph_node(CASE WHEN registered.kind = 'person' THEN registered.id END) AS target ON true
            LEFT JOIN LATERAL read_model.detailed_identity(CASE WHEN target.entity_id IS NULL AND registered.kind = 'person'
                THEN registered.id END) historical ON true
            WHERE registered.source_entity_id = @key AND registered.kind = @kind
              AND coalesce(target.kind, historical.kind) = @kind
            HAVING count(DISTINCT coalesce(target.entity_id, historical.entity_id)) = 1
            """, new { key, kind }, token)).SingleOrDefault();
    }

    private const string VisibleIdentityConditions = """
        NOT EXISTS (
            SELECT FROM ingestion.withdrawn_document AS withdrawn
            WHERE withdrawn.id = document.id OFFSET 0
        )
        """;

    // A withdrawn role cannot keep serving as the proof of its organization.
    internal const string EntryEvidence = """
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = CASE
                WHEN entry.kind = 'organization' AND EXISTS (
                    SELECT FROM ingestion.organization_observation org
                    JOIN ingestion.batch b ON b.id = org.batch_id
                    WHERE org.observation_id = entry.observation_id
                      AND (org.organization_kind IN ('declared_organization', 'declared_municipality')
                           OR (org.organization_kind = 'documented_organization' AND b.publication_scope = ''))
                ) THEN (
                    SELECT role.observation_id FROM read_model.projected_position AS role
                    JOIN ingestion.organization_observation org ON org.observation_id = entry.observation_id
                    WHERE (role.organization_id, role.source, role.revision) =
                          (entry.entity_id, entry.source, entry.revision)
                      AND (org.organization_kind = 'documented_organization' OR role.source_record_id = (
                          SELECT source_record_id FROM ingestion.observation WHERE id = entry.observation_id))
                      AND EXISTS (
                          WITH candidate AS (SELECT role.observation_id AS id, role.person_id, role.organization_id)
                          SELECT 1
        """ + "\n" + VisiblePosition + "\n" + """
                      )
                    ORDER BY role.observation_id LIMIT 1
                ) ELSE entry.observation_id END
            LIMIT 1
        ) AS proof
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (entry.source, coalesce(linked.document_id, entry.document_id))
        JOIN ingestion.batch AS proof_batch ON proof_batch.id = proof.batch_id
        LEFT JOIN read_model.admitted_origin AS retained ON retained.observation_id = proof.id
        """;

    private async Task<EntityDetail?> EntityAsync(Guid id, CancellationToken token, bool observed = false)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
        var root = await new GraphIdentityReads(connection, transaction, token).ResolveAsync(id);
        var target = observed && root?.Kind == "person" ? id : root?.Id ?? id;
        const string requested = "WITH requested AS (SELECT @target::uuid AS id)";
        return await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition(
            requested + "\n" + EntityQuery + "\nWHERE " + VisibleIdentityConditions,
            new { target }, transaction, commandTimeout: 2, cancellationToken: token));
    }

    private const string EntityQuery = $$"""
            SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name, entry.source,
                   entry.source_entity_id AS SourceId, coalesce(retained.revision, proof_batch.revision) AS revision,
                   proof.assertion_kind AS AssertionKind,
                   proof.external_id AS ObservationKey, proof.source_record_id AS SourceRecordId,
                   proof.locator, proof.observed_on::text AS ObservedOn,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license, proof.document_references AS OtherReferences,
                   proof.kind AS EvidenceKind, read_model.directory_identity_state(entry.entity_id) AS IdentityState,
                   organization.organization_kind AS OrganizationKind, organization.original_type AS OriginalType,
                   {{CanonicalDirectoryReads.OrganizationSubtitle}} AS Subtitle,
                   coalesce(organization.published_acronym, organization.acronym) AS Acronym, organization.mission,
                   CASE WHEN organization.organization_kind = 'registered_interest_organization'
                       THEN proof.document_references[1] ELSE organization.website END AS WebsiteValue,
                   organization.usage_name AS UsageName, organization.lobbying_sectors AS Sectors, organization.lobbying_categories AS LobbyingCategories,
                   organization.former_names AS FormerNames,
                   CASE WHEN organization.organization_kind = 'documented_organization' AND EXISTS (
                            SELECT FROM ingestion.position_observation role
                            JOIN ingestion.biography_organization_attestation evidence ON evidence.role_observation_id = role.observation_id
                            WHERE (role.batch_id, role.organization_key) = (organization.batch_id, organization.source_entity_id))
                        THEN ARRAY(SELECT DISTINCT 'siren:' || verified.siren FROM knowledge.organization_siren verified
                                   WHERE verified.observation_id = organization.observation_id)
                        ELSE organization.registry_identifiers END AS RegistryIdentifiers,
                   organization.invalid_siret AS InvalidSiret, CASE WHEN organization.organization_kind = 'declared_municipality' THEN (
                       SELECT ARRAY[proof.locator, role.municipality_code_locator]
                       FROM ingestion.position_observation AS role
                       WHERE role.observation_id = proof.id AND role.municipality_code_locator IS NOT NULL
                   ) ELSE organization.lobbying_locators END AS Locators,
                   document.collected_at AS CollectedAt, document.published_on::text AS PublishedOn, document.id AS DocumentId,
                   CASE WHEN entry.kind = 'person' THEN (
                       SELECT json_agg(json_build_object(
                           'Label', p.title, 'Source', p.source, 'Revision', p.revision, 'ObservationKey', p.external_id,
                           'PersonId', p.person_id, 'SourceId', actor.source_entity_id, 'ChamberId', p.organization_id)
                           ORDER BY p.observation_id)::text
                       -- Confirm membership only for an alias with parliamentary data.
                       FROM (
                           SELECT entry.entity_id
                           UNION SELECT alias_id FROM read_model.search_alias WHERE canonical_id = entry.entity_id
                       ) AS candidate
                       JOIN read_model.projected_identity AS actor USING (entity_id)
                       JOIN read_model.directory_current_revision USING (source, revision)
                       CROSS JOIN LATERAL (
                           SELECT p.* FROM read_model.position AS p
                           WHERE (p.person_id, p.source, p.revision) = (actor.entity_id, actor.source, actor.revision)
                             AND ((p.position_kind = 'declared_profession' AND p.assertion_kind = 'declaration'
                                   AND p.organization_id IS NULL)
                               OR (p.position_kind = 'parliamentary_mandate' AND EXISTS (
                                   SELECT FROM read_model.projected_identity AS org
                                   JOIN ingestion.organization_observation AS detail USING (observation_id)
                                   WHERE org.entity_id = p.organization_id AND detail.organization_kind = 'parliamentary_chamber'
                               )))
                           OFFSET 0
                       ) AS p
                       WHERE p.person_id = entry.entity_id OR EXISTS (
                           SELECT FROM read_model.graph_incidence(entry.entity_id, 'person', 0) AS links
                           WHERE p.person_id = ANY(links.members)
                       )
                   ) END AS ParliamentaryData
            FROM requested CROSS JOIN LATERAL read_model.detailed_identity(requested.id) AS entry
            """ + "\n" + EntryEvidence + "\n" + """
            LEFT JOIN LATERAL (
                SELECT * FROM ingestion.organization_observation WHERE observation_id = entry.observation_id LIMIT 1
            ) AS organization ON true
            """;

    private static string CareerCandidates(string requested) => $"""
        SELECT observation_id, bool_and(proposed) AS proposed
        FROM (
            SELECT observation_id, false AS proposed FROM ({requested}) AS direct
            UNION ALL SELECT unnest(@episodePositions::bigint[]), true
        ) AS positions GROUP BY observation_id
        """;

    // A verified reading cites the exact XML row and edition, even in a later cumulative batch.
    // The declaration link still requires the filing to be independently public.
    private const string PositionDeclarationEvidence = """
        LEFT JOIN LATERAL (
            SELECT filing.filed_value, filing.filed_precision, filing.provider_id, filing.provider_version,
                   coalesce(current_filing.revision, original_batch.revision) AS revision,
                   starts_with(batch.publication_scope, 'reading:') AS is_reading,
                   current_filing.external_id AS declaration_key,
                   CASE WHEN EXISTS (
                       SELECT FROM read_model.position AS visible
                       JOIN knowledge.published_revision AS published USING (source, revision)
                       WHERE visible.observation_id = origin.id AND published.visible
                   ) THEN origin.external_id END AS original_position_key
            FROM ingestion.batch AS batch
            LEFT JOIN knowledge.document_support AS reviewed ON reviewed.external_id = evidence.external_id
                AND (reviewed.source, reviewed.scope, reviewed.document_id) = (batch.source, batch.publication_scope, document.id)
                AND reviewed.withdrawn_at IS NULL
            -- A hidden collective title still locates its filing. Each public link is checked separately above.
            LEFT JOIN ingestion.observation origin ON origin.id = reviewed.original_observation_id
                AND origin.assertion_kind = 'declaration'
            LEFT JOIN ingestion.batch AS original_batch ON original_batch.source = batch.source
                AND original_batch.id = CASE WHEN starts_with(batch.publication_scope, 'reading:') THEN origin.batch_id ELSE batch.id END
            LEFT JOIN LATERAL (
                SELECT detail.*, proof.external_id
                FROM ingestion.observation AS stored
                CROSS JOIN LATERAL (
                    SELECT id, external_id FROM ingestion.public_observation WHERE id = stored.id LIMIT 1
                ) AS proof
                JOIN ingestion.declaration_observation AS detail ON detail.observation_id = proof.id
                WHERE (stored.batch_id, stored.external_id) = (original_batch.id,
                    CASE WHEN starts_with(batch.publication_scope, 'reading:') THEN origin.source_record_id ELSE evidence.source_record_id END)
                LIMIT 1
            ) AS filing ON true
            -- A later export can leave this filing unchanged at another locator.
            LEFT JOIN LATERAL (
                SELECT visible.revision, visible.external_id
                FROM knowledge.source_projection AS current
                JOIN ingestion.batch AS edition USING (source, revision)
                JOIN ingestion.observation AS item ON (item.batch_id, item.external_id) = (edition.id, filing.external_id)
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.declaration WHERE observation_id = item.id LIMIT 1
                ) AS visible
                JOIN read_model.directory_current_revision AS active
                  ON (active.source, active.revision) = (visible.source, visible.revision)
                WHERE current.source = batch.source AND (visible.provider_id, visible.provider_version, visible.declaration_kind)
                    = (filing.provider_id, filing.provider_version, filing.declaration_kind)
                LIMIT 1
            ) AS current_filing ON true
            WHERE batch.id = evidence.batch_id AND evidence.kind = 'position' AND evidence.assertion_kind = 'declaration'
            LIMIT 1
        ) AS declared ON true
        """;

    private async Task<IResult> PositionsAsync(Guid id, long after, int size, CancellationToken token,
        bool chronological = false, string? start = null, string? observed = null, int skip = 0)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan",
            transaction: transaction, cancellationToken: token));
        var identities = new GraphIdentityReads(connection, transaction, token);
        var root = await identities.ResolveAsync(id);
        var members = root is null ? [] : (await identities.ScopesAsync([(root.Id, root.Kind)], 0)).Single().Members;
        if (members.Length == 0 && chronological)
            return Results.NotFound();

        // The numeric cursor addresses individual observations. The chronology
        // selects one local row per episode, retaining the same shared fact id.
        // Pass the floor as text because Npgsql maps DateOnly.MinValue to infinity.
        const string direct = """
            SELECT observation_id FROM read_model.projected_position
            WHERE person_id = ANY(@members) OR organization_id = ANY(@members)
            """;
        var person = root?.Kind == "person";
        var plan = await PositionEpisodes.ForMembersAsync(connection, transaction, members, person, token, collapse: chronological);
        var requested = CareerCandidates(person ? direct : direct + "\nUNION\n" + CorporateBoundPositions);
        var dated = $"""
            SELECT p.observation_id AS id, coalesce(d.effective_from, DATE '0001-01-01')::text AS start_date,
                   coalesce(o.observed_on, DATE '0001-01-01')::text AS observation_date, p.proposed
            FROM ({requested}) AS p
            JOIN ingestion.position_observation d ON d.observation_id = p.observation_id
            JOIN ingestion.observation o ON o.id = p.observation_id
            WHERE (@after = 0 OR (coalesce(d.effective_from, DATE '0001-01-01'),
                   coalesce(o.observed_on, DATE '0001-01-01'), p.observation_id) <
                   (@start::text::date, @observed::text::date, @after))
            ORDER BY start_date DESC, observation_date DESC, id DESC
            """;
        var byId = $"""
            SELECT observation_id AS id, NULL::text, NULL::text, p.proposed
            FROM ({requested}) AS p
            WHERE observation_id > @after
            ORDER BY id
            """;
        var (keys, witnesses) = await VisibleKeysAsync(connection, transaction, plan, chronological ? dated : byId,
            new { members, after, start, observed, episodePositions = plan.Proposals }, skip, size + 1, token);
        var selected = keys.Take(size).Select(k => k.Id).ToArray();
        var items = await CareerPositionDetailsAsync(connection, transaction, selected, witnesses, token);
        await transaction.CommitAsync(token);
        object? next = null;
        if (keys.Count > size)
        {
            var last = keys[size - 1];
            next = chronological ? FormattableString.Invariant($"{last.Start}/{last.Observed}/{last.Id}") : last.Id;
        }
        return Results.Ok(new { items, next });
    }

    private static async Task<(List<(long Id, string? Start, string? Observed)> Keys,
        Dictionary<long, PositionEpisode> Witnesses)> VisibleKeysAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, PositionEpisodes plan, string order, object parameters,
        int skip, int take, CancellationToken token)
    {
        // Keep the remaining candidates in PostgreSQL. The transaction closes the cursor.
        await connection.ExecuteAsync(new CommandDefinition("DECLARE position_keys NO SCROLL CURSOR FOR " + order,
            parameters, transaction, commandTimeout: 2, cancellationToken: token));
        var selected = new List<(long Id, string? Start, string? Observed)>(take);
        Dictionary<long, PositionEpisode> witnesses = [];
        while (selected.Count < take)
        {
            // Only count earlier pages. The public collaboration already checks the employee,
            // employer, chamber, mandate and role. Reopen every delivered position as for its permalink.
            // Keep reading a whole page even when only one visible row remains.
            // A long run of supporting observations can otherwise cause one round trip per row.
            var counting = skip >= PositionPageSize;
            var count = plan.HasMandates ? PositionPageSize
                : counting ? Math.Min(skip, 200) : Math.Min(Math.Max(take + skip, PositionPageSize), 101);
            var candidates = (await connection.QueryAsync<(long Id, string? Start, string? Observed, bool Proposed)>(new CommandDefinition(
                FormattableString.Invariant($"FETCH FORWARD {count} FROM position_keys"),
                transaction: transaction, commandTimeout: 2, cancellationToken: token))).AsList();
            if (candidates.Count == 0)
                break;

            var chunk = candidates.Select(k => k.Id).ToArray();
            const string page = """
                WITH requested AS MATERIALIZED (
                    SELECT observation_id AS id, person_id, organization_id, employer_position_observation_id
                    FROM read_model.projected_position WHERE observation_id = ANY(@chunk)
                ), counted AS MATERIALIZED (
                    SELECT r.id FROM requested r
                    CROSS JOIN LATERAL (
                        SELECT FROM ingestion.public_parliamentary_collaboration AS live
                        WHERE live.observation_id = r.id AND live.person_id = r.person_id LIMIT 1
                    ) AS proof
                    WHERE @counting AND r.employer_position_observation_id IS NOT NULL
                ), candidate AS MATERIALIZED (
                    SELECT * FROM requested WHERE id NOT IN (SELECT id FROM counted)
                )
                SELECT id FROM counted UNION ALL SELECT position.observation_id
                """ + "\n" + VisiblePosition;
            var visible = (await connection.QueryAsync<long>(new CommandDefinition(page,
                new { chunk, counting }, transaction, commandTimeout: 2, cancellationToken: token))).ToHashSet();
            var episodes = await plan.ForPageAsync(chunk, token);
            foreach (var key in candidates)
            {
                if (!visible.Contains(key.Id) || episodes.Hidden.Contains(key.Id) ||
                    key.Proposed && !episodes.Additional.Contains(key.Id))
                    continue;
                if (skip > 0)
                    skip--;
                else
                {
                    selected.Add((key.Id, key.Start, key.Observed));
                    if (episodes.Episodes.TryGetValue(key.Id, out var support))
                        witnesses.Add(key.Id, support);
                    if (selected.Count == take)
                        break;
                }
            }
            if (candidates.Count < count)
                break;
        }
        return (selected, witnesses);
    }

    private static async Task<List<PositionDetail>> PositionDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] selected, CancellationToken token)
    {
        var positions = (await connection.QueryAsync<PositionDetail>(new CommandDefinition("""
            SELECT position.observation_id AS EvidenceId, position.person_id AS PersonId,
                   position.organization_id AS OrganizationId, detail.title, detail.position_kind AS PositionKind,
                   detail.temporal_status AS TemporalStatus, evidence.observed_on::text AS ObservedOn,
                   CASE detail.effective_from_precision
                       WHEN 'year' THEN to_char(detail.effective_from, 'YYYY')
                       WHEN 'month' THEN to_char(detail.effective_from, 'YYYY-MM')
                       WHEN 'second' THEN detail.effective_from::text || 'T' || right(timing.effective_from_raw, 8)
                       ELSE detail.effective_from::text END AS EffectiveFrom,
                   CASE detail.effective_to_precision
                       WHEN 'year' THEN to_char(detail.effective_to, 'YYYY')
                       WHEN 'month' THEN to_char(detail.effective_to, 'YYYY-MM')
                       WHEN 'second' THEN detail.effective_to::text || 'T' || right(timing.effective_to_raw, 8)
                       ELSE detail.effective_to::text END AS EffectiveTo,
                   coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END) AS EffectiveFromPrecision,
                   coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END) AS EffectiveToPrecision,
                   timing.temporal_conflict AS TemporalConflict,
                   detail.declared_retained AS DeclaredRetained,
                   CASE WHEN detail.position_kind = 'parliamentary_mandate' THEN detail.source_published_on
                        ELSE coalesce(detail.source_published_on, document.published_on) END::text AS PublishedOn, office.sector,
                   position.source, coalesce(origin.revision, position.revision) AS revision, evidence.assertion_kind AS AssertionKind,
                   position.external_id AS ObservationKey, evidence.locator,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license,
                   read_model.position_references(evidence.id, evidence.document_references) AS OtherReferences,
                   person.display_name AS PersonName, organization.display_name AS OrganizationName,
                   hearing.observation_id IS NOT NULL AS IsHearing, hearing.hearing_on::text AS HearingOn,
                   timing.effective_from_raw AS EffectiveFromRaw,
                   timing.effective_to_raw AS EffectiveToRaw,
                   declared.filed_value AS FiledOn, declared.filed_precision AS FiledPrecision,
                   coalesce(declared.is_reading, false) AS IsDeclarationReading,
                   declared.revision AS DeclarationRevision, declared.declaration_key AS DeclarationKey,
                   declared.original_position_key AS OriginalPositionKey,
                   CASE WHEN declared.declaration_key IS NOT NULL THEN declared.provider_id END AS DeclarationId,
                   CASE WHEN declared.declaration_key IS NOT NULL THEN declared.provider_version END AS DeclarationVersion,
                   detail.municipality_code AS MunicipalityCode, detail.municipality_code_locator AS MunicipalityCodeLocator,
                   document.collected_at AS CollectedAt,
                   period.mandate_period::text AS MandatePeriodData, period.function_period::text AS FunctionPeriodData,
                   CASE WHEN detail.position_kind <> 'elected_mandate' THEN detail.affiliation_identity_role END AS AffiliationRole
            FROM read_model.projected_position AS position
            JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
            LEFT JOIN read_model.admitted_origin AS origin ON origin.observation_id = position.observation_id
            JOIN read_model.graph_position_time AS timing ON timing.observation_id = position.observation_id
            LEFT JOIN read_model.position_period AS period ON period.observation_id = position.observation_id
            LEFT JOIN read_model.hearing ON hearing.observation_id = position.observation_id
            """ + "\n" + PositionEvidence + "\n" + PositionDeclarationEvidence + "\n" + """
            LEFT JOIN ingestion.organization_observation AS office ON office.observation_id = organization.observation_id
            WHERE position.observation_id = ANY(@keys)
            ORDER BY array_position(@keys, position.observation_id)
            """, new { keys = selected }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();
        await AttachBodaccMandatesAsync(connection, transaction, positions, token);
        await AttachParliamentaryEmployersAsync(connection, transaction, positions, token);
        var ids = positions.Where(position => position.MunicipalityCode is not null)
            .Select(position => position.EvidenceId).ToArray();
        if (ids.Length == 0)
            return positions;

        var rows = await connection.QueryAsync<MunicipalMandateRow, MunicipalSource, (MunicipalMandateRow Mandate, MunicipalSource Source)>(
            new CommandDefinition(MunicipalProofs, new { ids }, transaction, commandTimeout: 2, cancellationToken: token),
            static (mandate, source) => (mandate, source), splitOn: "DocumentKey");
        var proofs = rows.GroupBy(row => row.Mandate.PositionObservationId).ToDictionary(group => group.Key, group =>
        {
            var mandate = group.First().Mandate;
            return new MunicipalMandate(mandate.MunicipalityCode, mandate.MunicipalityCodeLocator, mandate.MunicipalityNameLocator,
                mandate.Siren, mandate.LegalUnitId, mandate.CheckedAt, group.Select(row => row.Source).ToArray());
        });
        for (var index = 0; index < positions.Count; index++)
        {
            if (proofs.TryGetValue(positions[index].EvidenceId, out var proof))
                positions[index] = positions[index] with { MunicipalMandate = proof };
        }
        return positions;
    }

    private const string MunicipalProofs = """
        WITH matched AS MATERIALIZED (
            SELECT mandate.* FROM unnest(@ids) AS requested(id)
            JOIN LATERAL (
                SELECT * FROM read_model.hatvp_municipal_mandate WHERE position_observation_id = requested.id LIMIT 1
            ) AS mandate ON true
        )
        SELECT mandate.position_observation_id AS PositionObservationId, mandate.municipality_code AS MunicipalityCode,
               mandate.municipality_code_locator AS MunicipalityCodeLocator, mandate.municipality_name_locator AS MunicipalityNameLocator,
               mandate.siren, mandate.legal_unit_id AS LegalUnitId, mandate.checked_at AS CheckedAt,
               document.external_id AS DocumentKey, document.url AS DocumentUrl, document.sha256 AS DocumentSha256,
               document.producer, document.title AS Document, document.license, document.published_on::text AS PublishedOn,
               proof.observed_at AS CollectedAt, document.source, proof.locator, proof.nature, proof.revision, proof.external_id AS ObservationKey
        FROM matched AS mandate
        JOIN LATERAL (
            SELECT reference.document_id, reference.locator, reference.nature, reference.observed_at,
                   NULL::bigint AS revision, NULL::text AS external_id
            FROM ingestion.hatvp_municipal_reference AS reference WHERE reference.position_observation_id = mandate.position_observation_id
            UNION ALL
            SELECT batch.document_id, observation.locator, 'legal-register', registry.collected_at, batch.revision, observation.external_id
            FROM ingestion.public_observation AS observation
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
            JOIN ingestion.document AS registry ON registry.id = batch.document_id
            WHERE observation.id = mandate.legal_unit_observation_id
        ) AS proof ON true
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY mandate.position_observation_id, proof.nature
        """;

    private sealed record MunicipalMandate(string MunicipalityCode, string MunicipalityCodeLocator, string MunicipalityNameLocator,
        string Siren, Guid LegalUnitId, DateTime CheckedAt, MunicipalSource[] Sources);

    private sealed record MunicipalSource(string DocumentKey, string DocumentUrl, string DocumentSha256, string Producer,
        string Document, string License, string? PublishedOn, DateTime CollectedAt, string Source, string Locator, string Nature,
        [property: JsonIgnore] long? Revision, [property: JsonIgnore] string? ObservationKey)
    {
        public string? SourceReference => Revision is { } revision && ObservationKey is not null
            ? Reference("organization", Source, revision, ObservationKey) : null;
    }

    private sealed record MunicipalMandateRow(long PositionObservationId, string MunicipalityCode, string MunicipalityCodeLocator,
        string MunicipalityNameLocator, string Siren, Guid LegalUnitId, DateTime CheckedAt);

    private const string VisibleRelationship = """
        FROM candidate
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.relationship
            WHERE (observation_id, subject_id, object_id) = (candidate.id, candidate.subject_id, candidate.object_id)
              AND relationship_type IN ('DIRECTORY_GROUPING', 'PART_OF') AND subject_id <> object_id
            LIMIT 1
        ) AS relationship
        JOIN read_model.projected_identity AS subject
          ON (subject.entity_id, subject.source, subject.revision, subject.document_id) =
             (relationship.subject_id, relationship.source, relationship.revision, relationship.document_id)
        JOIN read_model.projected_identity AS object
          ON (object.entity_id, object.source, object.revision, object.document_id) =
             (relationship.object_id, relationship.source, relationship.revision, relationship.document_id)
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = relationship.observation_id LIMIT 1
        ) AS evidence
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = relationship.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (relationship.source, coalesce(linked.document_id, relationship.document_id))
        WHERE subject.kind = 'organization' AND object.kind = 'organization'
          AND read_model.observation_is_published(relationship.observation_id)
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = subject.observation_id OFFSET 0)
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = object.observation_id OFFSET 0)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked_proof
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked_proof.document_id
              WHERE linked_proof.observation_id IN (relationship.observation_id, subject.observation_id, object.observation_id)
              OFFSET 0
          )
        """;

    private async Task<(IReadOnlyList<RelationshipDetail> Items, long? Next)> RelationshipsAsync(
        Guid id, long after, int size, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var items = new List<RelationshipDetail>(size + 1);
        var chunk = size + 1;

        // Check a bounded slice of the relationship indexes, then advance over withdrawals as needed.
        while (items.Count <= size)
        {
            var rows = (await connection.QueryAsync<RelationshipDetail>(new CommandDefinition("""
                WITH candidate AS MATERIALIZED (
                    (SELECT observation_id AS id, subject_id, object_id FROM read_model.projected_relationship
                     WHERE subject_id = @id AND observation_id > @after
                     ORDER BY observation_id LIMIT @chunk)
                    UNION
                    (SELECT observation_id AS id, subject_id, object_id FROM read_model.projected_relationship
                     WHERE object_id = @id AND observation_id > @after
                     ORDER BY observation_id LIMIT @chunk)
                    ORDER BY id LIMIT @chunk
                ), visible AS MATERIALIZED (
                    SELECT relationship.observation_id AS EvidenceId, relationship.subject_id AS SubjectId,
                           subject.display_name AS SubjectName, relationship.object_id AS ObjectId,
                           object.display_name AS ObjectName, relationship.relationship_type AS RelationshipType,
                           evidence.observed_on::text AS ObservedOn, relationship.source, relationship.revision,
                           evidence.assertion_kind AS AssertionKind, relationship.external_id AS ObservationKey, evidence.locator,
                           document.producer, document.title AS Document, document.url AS DocumentUrl,
                           document.external_id AS DocumentKey, document.version AS DocumentVersion,
                           document.sha256 AS DocumentSha256, document.license, evidence.document_references AS OtherReferences
                """ + "\n" + VisibleRelationship + "\n" + """
                )
                SELECT candidate.id AS CandidateId, visible.* FROM candidate
                LEFT JOIN visible ON visible.EvidenceId = candidate.id
                ORDER BY candidate.id
                """, new { id, after, chunk }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();

            items.AddRange(rows.Where(row => row.EvidenceId.HasValue));
            if (rows.Count < chunk)
                break;

            after = rows[^1].CandidateId;
            chunk = 100;
        }

        await transaction.CommitAsync(token);
        return (items.Take(size).ToArray(), items.Count > size ? items[size - 1].EvidenceId : null);
    }

    private Task<List<DeclarationDetail>> DeclarationsAsync(Guid id, long after, int limit, CancellationToken token) =>
        CanonicalDirectoryReads.ReadRowsAsync<DeclarationDetail>(dataSource, """
            WITH root AS MATERIALIZED (
                SELECT entity_id FROM read_model.resolve_public_graph_node((SELECT id FROM knowledge.identity WHERE id = @id AND kind = 'person')) WHERE kind = 'person'
            )
            SELECT item.*
            FROM root
            CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, 'person', 0) AS incidence
            CROSS JOIN LATERAL (SELECT DISTINCT unnest(incidence.members) AS entity_id) AS member
            CROSS JOIN LATERAL (
                SELECT declaration.observation_id AS EvidenceId, declaration.person_id AS PersonId,
                       declaration.source, declaration.provider_id AS ProviderId, declaration.provider_version AS ProviderVersion,
                       declaration.declaration_kind AS DeclarationKind, declaration.filed_value AS FiledOn,
                       declaration.filed_precision AS FiledPrecision, declaration.external_id AS ObservationKey,
                       declaration.locator, document.url AS DocumentUrl, document.version AS DocumentVersion,
                       document.sha256 AS DocumentSha256, document.license, declaration.revision, document.producer
                FROM (
                    SELECT observation_id AS id, person_id
                    FROM knowledge.declaration
                    WHERE person_id = member.entity_id AND observation_id > @after
                ) AS candidate
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.declaration
                    WHERE (observation_id, person_id) = (candidate.id, candidate.person_id)
                    LIMIT 1
                ) AS declaration
                JOIN knowledge.published_revision AS published
                  ON (published.source, published.revision) = (declaration.source, declaration.revision) AND published.visible
                LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = declaration.observation_id
                JOIN ingestion.document AS document ON (document.source, document.id) =
                    (declaration.source, coalesce(linked.document_id, declaration.document_id))
                WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id OFFSET 0)
                ORDER BY candidate.id LIMIT @limit
            ) AS item
            ORDER BY item.EvidenceId LIMIT @limit
            """, new { id, after, limit }, token);

    private Task<List<InterestDetail>> InterestsAsync(Guid id, long after, int limit, CancellationToken token) =>
        CanonicalDirectoryReads.ReadRowsAsync<InterestDetail>(dataSource, """
            WITH root AS MATERIALIZED (
                SELECT entity_id FROM read_model.resolve_public_graph_node((SELECT id FROM knowledge.identity WHERE id = @id AND kind = 'person')) WHERE kind = 'person'
            ), holdings AS MATERIALIZED (
                SELECT item.*
                FROM root
                CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, 'person', 0) AS incidence
                CROSS JOIN LATERAL (SELECT DISTINCT unnest(incidence.members) AS entity_id) AS member
                CROSS JOIN LATERAL (
                    SELECT visible.*, link.declaration_observation_id
                    FROM knowledge.declaration AS filing
                    JOIN knowledge.interest AS link ON link.declaration_observation_id = filing.observation_id
                    CROSS JOIN LATERAL (
                        SELECT * FROM read_model.interest
                        WHERE (observation_id, person_id) = (link.observation_id, filing.person_id) LIMIT 1
                    ) AS visible
                    WHERE filing.person_id = member.entity_id AND link.observation_id > @after
                    ORDER BY link.observation_id LIMIT @limit
                ) AS item
                ORDER BY item.observation_id LIMIT @limit
            )
            SELECT i.observation_id AS EvidenceId, i.issuer_name AS Title, i.interest_kind AS InterestKind,
                   i.source, i.revision, proof.external_id AS ObservationKey, proof.source_record_id AS DeclarationKey,
                   proof.locator, proof.assertion_kind AS AssertionKind, document.title AS Document,
                   document.url AS DocumentUrl, document.version AS DocumentVersion, document.external_id AS DocumentKey,
                   document.collected_at AS CollectedAt, document.producer, document.license,
                   proof.document_references AS OtherReferences, i.filed_value AS FiledValue, i.filed_precision AS FiledPrecision,
                   i.provider_id AS DeclarationId, i.provider_version AS DeclarationVersion,
                   i.capital_percentage::text AS CapitalPercentage, i.share_count::text AS ShareCount,
                   i.valuation_euro::text AS ValuationEuro, read_model.filing_url(i.declaration_observation_id) AS DeclarationUrl
            FROM root
            LEFT JOIN holdings AS i ON true
            LEFT JOIN ingestion.observation AS proof ON proof.id = i.observation_id
            LEFT JOIN ingestion.document AS document ON document.id = i.document_id
            ORDER BY i.observation_id
            """, new { id, after, limit }, token);

    private const string EvidenceQuery = """
        SELECT coalesce(holder.title, document.title) AS Title, document.producer, document.external_id AS ExternalId,
               document.url, document.version, document.sha256, document.license, document.collected_at AS CollectedAt,
               CASE WHEN holder.observation_id IS NOT NULL THEN evidence.observed_on
                    WHEN position.position_kind = 'parliamentary_mandate' THEN position.source_published_on
                    WHEN @Kind IN ('lobbying_activity', 'lobbying_exercise', 'lobbying_client') THEN evidence.observed_on
                    ELSE coalesce(position.source_published_on, detail.published_on, document.published_on) END::text AS PublishedAt,
               document.provider_updated_at AS UpdatedAt, evidence.observed_on::text AS ObservedAt,
               coalesce(allowed.detail_locator, evidence.locator) AS Locator,
               evidence.document_references AS References, evidence.assertion_kind AS AssertionKind,
               CASE WHEN @Kind = 'interest' THEN read_model.filing_url(filing.observation_id)
                    WHEN holder.observation_id IS NOT NULL THEN evidence.document_references[1]
                    WHEN decision.article_id ~ '^JORFARTI[0-9]{12}$'
                        THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || decision.article_id
                    WHEN @Kind IN ('amendment', 'amendment-author') THEN (
                   SELECT record_url FROM read_model.parliament_amendment WHERE observation_id = evidence.id
               ) WHEN cardinality(evidence.document_references) = 1 AND EXISTS (
                   SELECT FROM ingestion.organization_observation notice
                   WHERE notice.observation_id = evidence.id AND notice.organization_kind IN ('administrative_service', 'directory_group')
               ) THEN evidence.document_references[1] END AS RecordUrl,
               CASE WHEN allowed.detail_locator IS NOT NULL THEN evidence.locator ELSE detail.context_locator END AS ContextLocator,
               coalesce(holder.article_excerpt, detail.excerpt) AS Excerpt, coalesce(declared.filed_value, detail.filed_at) AS FiledAt,
               coalesce(declared.provider_id, filing.provider_id) AS DeclarationId,
               coalesce(declared.provider_version, filing.provider_version) AS DeclarationVersion,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN position.declared_retained END AS DeclaredRetained,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN
                   CASE position.effective_from_precision
                       WHEN 'year' THEN to_char(position.effective_from, 'YYYY')
                       WHEN 'month' THEN to_char(position.effective_from, 'YYYY-MM')
                       WHEN 'second' THEN position.effective_from::text || 'T' || right(position.effective_from_raw, 8)
                       ELSE position.effective_from::text END END AS DeclaredStartDate,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN
                   CASE position.effective_to_precision
                       WHEN 'year' THEN to_char(position.effective_to, 'YYYY')
                       WHEN 'month' THEN to_char(position.effective_to, 'YYYY-MM')
                       WHEN 'second' THEN position.effective_to::text || 'T' || right(position.effective_to_raw, 8)
                       ELSE position.effective_to::text END END AS DeclaredEndDate,
               position.elected_at::text AS ElectedAt, position.source_status AS SourceStatus,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN position.effective_from_raw END AS DeclaredStartDateRaw,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN position.effective_to_raw END AS DeclaredEndDateRaw,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN
                   coalesce(position.effective_from_precision, CASE WHEN position.effective_from IS NOT NULL THEN 'day' END)
               END AS DeclaredStartDatePrecision,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN
                   coalesce(position.effective_to_precision, CASE WHEN position.effective_to IS NOT NULL THEN 'day' END)
               END AS DeclaredEndDatePrecision,
               CASE WHEN evidence.assertion_kind = 'declaration' THEN position.temporal_conflict END AS DeclaredDateConflict,
               declared.filed_precision AS FiledPrecision,
               evidence.kind = 'position' AND evidence.assertion_kind = 'declaration' AS IsDeclaredPosition,
               coalesce(declared.is_reading, false) AS IsDeclarationReading,
               declared.revision AS DeclarationRevision, declared.declaration_key AS DeclarationKey,
               declared.original_position_key AS OriginalPositionKey,
               CASE WHEN decision.observation_id IS NOT NULL THEN
                       array_remove(ARRAY[decision.cabinet_issuer ->> 'authorityLocator', decision.context_locator,
                           evidence.locator, decision.cabinet_issuer ->> 'signatureLocator'], NULL)
                   WHEN holder.observation_id IS NOT NULL THEN
                       array_remove(ARRAY[evidence.locator, holder.structure_locator] || allowed.citation_locators
                           || ARRAY[holder.signature_locator], NULL)
                   WHEN @Kind = 'lobbying_activity' THEN
                   ARRAY[evidence.locator] || ARRAY(
                       SELECT locator FROM ingestion.lobbying_action_detail
                       WHERE activity_observation_id = evidence.id ORDER BY ordinal)
                   WHEN position.municipality_code_locator IS NOT NULL THEN
                       ARRAY[evidence.locator, position.municipality_code_locator]
                   WHEN evidence.kind = 'organization' THEN
                       (SELECT lobbying_locators FROM ingestion.organization_observation
                        WHERE observation_id = evidence.id AND organization_kind = 'registered_interest_organization')
               END AS Locators, decision.context_excerpt AS ContextExcerpt,
               decision.cabinet_issuer ->> 'authorityExcerpt' AS AuthorityExcerpt,
               coalesce(holder.signature_excerpt, decision.cabinet_issuer ->> 'signatureExcerpt') AS SignatureExcerpt,
               period.mandate_period::text AS MandatePeriodData, period.function_period::text AS FunctionPeriodData,
               CASE WHEN evidence.kind = 'position' THEN read_model.position_revision_evidence(evidence.id)::text
               END AS CorrectionHistoryData,
               deposit.closing_date AS ClosingDate, deposit.closing_precision AS ClosingPrecision,
               deposit.closing_raw AS ClosingRaw, deposit.closing_locator AS ClosingLocator, deposit.deposit_type AS DepositType
        FROM allowed
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = allowed.id LIMIT 1
        ) AS evidence
        JOIN ingestion.document AS document ON (document.source, document.id) = (@Source, allowed.document_id)
        LEFT JOIN ingestion.filing_edition AS deposit
          ON (deposit.batch_id, deposit.document_id) = (evidence.batch_id, document.id)
         AND deposit.active AND NOT deposit.revoked
        LEFT JOIN ingestion.nominal_decision_observation AS decision ON @Kind = 'decision' AND decision.observation_id = evidence.id
        LEFT JOIN ingestion.official_holder_attestation AS holder
          ON @Kind = 'official_holder_attestation' AND evidence.kind = @Kind AND holder.observation_id = evidence.id
        LEFT JOIN ingestion.position_observation AS position ON position.observation_id = evidence.id
        LEFT JOIN read_model.position_period AS period ON period.observation_id = evidence.id
        """ + "\n" + PositionDeclarationEvidence + "\n" + """
        LEFT JOIN ingestion.observation AS declaration
          ON evidence.assertion_kind = 'declaration' AND declaration.kind = 'declaration'
         AND (declaration.batch_id, declaration.external_id) = (evidence.batch_id, evidence.source_record_id)
        LEFT JOIN LATERAL (
            SELECT * FROM read_model.source_excerpt
            WHERE observation_id = CASE WHEN @Kind IN ('decision', 'interest', 'declaration') THEN evidence.id ELSE declaration.id END
              AND kind = CASE WHEN @Kind IN ('decision', 'interest', 'declaration') THEN @Kind ELSE 'declaration' END
            LIMIT 1
        ) AS detail ON true
        LEFT JOIN ingestion.declaration_observation AS filing
          ON filing.observation_id = CASE WHEN detail.kind = 'declaration' THEN detail.observation_id
              WHEN detail.kind = 'interest' THEN declaration.id END
        WHERE (@Kind NOT IN ('decision', 'interest', 'declaration') OR detail.observation_id IS NOT NULL)
          AND (@Kind <> 'official_holder_attestation' OR holder.observation_id IS NOT NULL)
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id OFFSET 0)
        """;

    private const string ObservationKey = """
        WITH observation_key AS MATERIALIZED (
            SELECT observation.id, batch.source, batch.revision, batch.document_id, batch.publication_scope
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS observation ON (observation.batch_id, observation.external_id) = (batch.id, @ParentObservationKey)
            WHERE (batch.source, batch.revision) = (@Source, @Revision)
        )
        """;

    private const string VisibleObservation = """
        SELECT key.id, coalesce(linked.document_id, key.document_id) AS document_id
        FROM observation_key AS key
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = key.id
        WHERE CASE WHEN @Kind IN ('entity', 'organization') AND EXISTS (
                  SELECT FROM ingestion.organization_observation org
                  WHERE org.observation_id = key.id AND org.organization_kind = 'legal_unit')
              THEN EXISTS (SELECT FROM read_model.legal_unit_directory WHERE observation_id = key.id OFFSET 0)
              ELSE read_model.observation_is_published(key.id) END
        """;

    private const string ProcurementProof = """
        WITH edition AS MATERIALIZED (
            SELECT id FROM ingestion.batch WHERE (source, revision) = (@Source, @Revision)
        ), observation_key AS MATERIALIZED (
            SELECT observation.id
            FROM edition JOIN ingestion.observation AS observation ON observation.batch_id = edition.id
            WHERE observation.external_id IN (@ObservationKey, @ParentObservationKey)
            UNION
            SELECT party.observation_id
            FROM edition JOIN ingestion.public_contract_party AS party ON party.batch_id = edition.id
            WHERE party.observation_key = @ObservationKey
        )
        SELECT key.id, coalesce(linked.document_id, contract.document_id) AS document_id, detail.locator AS detail_locator
        FROM observation_key AS key
        CROSS JOIN LATERAL (
            SELECT observation_key, document_id FROM read_model.public_contract_evidence
            WHERE observation_id = key.id LIMIT 1
        ) AS contract
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = key.id
        CROSS JOIN LATERAL (
            SELECT NULL::text AS locator WHERE @ObservationKey = contract.observation_key
            UNION ALL
            SELECT party.locator FROM read_model.public_contract_party AS party
            WHERE party.observation_id = key.id AND party.observation_key = @ObservationKey
            UNION ALL
            SELECT modification.locator FROM read_model.public_contract_modification AS modification
            WHERE modification.observation_id = key.id
              AND contract.observation_key || ':modification:' || modification.modification_ordinal = @ObservationKey
        ) AS detail
        """;

    private const string OfficialHolderProof = ObservationKey + """

        SELECT key.id, coalesce(linked.document_id, key.document_id) AS document_id, citations.locators AS citation_locators
        FROM observation_key AS key
        CROSS JOIN LATERAL (
            SELECT array_agg(DISTINCT support.citation_locator ORDER BY support.citation_locator) AS locators
            FROM read_model.holder_support AS support
            WHERE support.witness_observation_id = key.id
            HAVING count(*) > 0
        ) AS citations
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = key.id
        """;

    // Complete editions cite the selected identity. An independently published
    // scope can also cite a different public observation of that same identity.
    private const string VisibleIdentity = VisibleObservation + "\n" + """
        AND EXISTS (
            SELECT FROM knowledge.identity_evidence AS binding
            CROSS JOIN LATERAL (
                SELECT entity_id, observation_id, source, kind
                FROM read_model.identity WHERE entity_id = binding.entity_id OFFSET 0
            ) AS identity
            WHERE binding.observation_id = key.id AND identity.source = key.source
              AND (identity.kind = @Kind OR @Kind = 'entity')
              AND (identity.observation_id = key.id
                  OR EXISTS (SELECT FROM knowledge.current_filing f
                             WHERE (f.entity_id, f.observation_id) = (identity.entity_id, key.id))
                  OR (@Kind = 'entity' AND key.publication_scope <> '' AND NOT EXISTS (
                      SELECT FROM ingestion.organization_observation AS unit
                      WHERE unit.observation_id = identity.observation_id AND unit.organization_kind = 'legal_unit'
                        AND unit.siren_evidence IS DISTINCT FROM 'Attestation'
                  )))
              AND (@Kind <> 'entity' OR NOT EXISTS (
                  SELECT FROM ingestion.organization_observation org
                  WHERE org.observation_id = key.id AND
                        (org.organization_kind IN ('declared_organization', 'declared_municipality')
                         OR (org.organization_kind = 'documented_organization' AND key.publication_scope = ''))
              ))
              AND (@Kind <> 'organization' OR NOT EXISTS (
                  SELECT FROM ingestion.organization_observation AS org
                  WHERE org.observation_id = key.id AND org.organization_kind = 'declared_organization'
              ) OR EXISTS (
                  SELECT FROM read_model.projected_position AS role
                  JOIN ingestion.public_observation AS active ON active.id = role.observation_id
                  JOIN ingestion.observation AS cited ON cited.id = key.id
                  WHERE role.organization_id = identity.entity_id
                    AND (role.source, role.revision, role.source_record_id, active.locator) =
                        (key.source, key.revision, cited.source_record_id, cited.locator)
              ))
        )
        UNION ALL
        -- A complete intermediate edition need never have been projected.
        -- Only its explicitly admitted participant can resolve this link.
        SELECT h.observation_id, linked.document_id
        FROM observation_key original
        JOIN ingestion.position_history h ON h.origin_id = original.id
        JOIN ingestion.observation_document linked ON linked.observation_id = h.observation_id
        WHERE EXISTS (
            SELECT FROM read_model.published_identity i
            WHERE (i.observation_id, i.source) = (h.observation_id, original.source)
              AND (i.kind = @Kind OR @Kind = 'entity') OFFSET 0
        )
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = original.id)
        """;

    private const string DuplicateFilingProof = ObservationKey + "\n" + """
        -- Two legacy selections may contain exactly the same document. Retain
        -- both permalinks while counting the active attachment only once.
        SELECT original.id, duplicate.document_id
        FROM observation_key original
        JOIN ingestion.observation_document duplicate ON duplicate.observation_id = original.id
        JOIN knowledge.identity_evidence owner ON owner.observation_id = original.id
        JOIN ingestion.observation evidence ON evidence.id = original.id
        JOIN ingestion.filing_edition previous ON (previous.batch_id, previous.document_id) =
            (evidence.batch_id, duplicate.document_id)
        JOIN knowledge.current_filing current ON (current.entity_id, current.document_id) =
            (owner.entity_id, duplicate.document_id)
        JOIN ingestion.observation active ON active.id = current.observation_id
        WHERE NOT previous.active AND NOT previous.notice_disputed AND NOT previous.notice_copy AND NOT previous.revoked
          AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = original.id OFFSET 0)
          AND (active.external_id, active.locator) = (evidence.external_id, evidence.locator)
          AND EXISTS (SELECT FROM read_model.legal_unit_directory d
                      WHERE d.observation_id = current.observation_id OFFSET 0)
        """;

    private const string RelationshipObservationKey = ObservationKey + """
        , candidate AS MATERIALIZED (
            SELECT key.id, stored.subject_id, stored.object_id
            FROM observation_key AS key
            JOIN read_model.projected_relationship AS stored
              ON (stored.observation_id, stored.source, stored.revision) = (key.id, key.source, key.revision)
        )
        """;

    // The actor and mandate may come from an archive edition even when the displayed person is consolidated.
    private const string DeclaredEmploymentProof = ObservationKey + """

        SELECT key.id, coalesce(linked.document_id, key.document_id) AS document_id
        FROM observation_key AS key
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = key.id
        WHERE EXISTS (
            -- Resolve the two people only for episodes attested by this observation.
            SELECT FROM (
                SELECT person_id, employer_person_id
                FROM read_model.declared_parliamentary_employment
                WHERE key.id IN (observation_id, employer_observation_id, employer_position_observation_id)
                OFFSET 0
            ) AS employment
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.person_id) AS worker
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.employer_person_id) AS elected
            WHERE worker.kind = 'person' AND elected.kind = 'person' AND worker.entity_id <> elected.entity_id
        )
        """;

    private async Task<DocumentaryEvidence?> EvidenceAsync(ProofReference reference, CancellationToken token)
    {
        const string positionKey = ObservationKey + """
            , candidate AS MATERIALIZED (
                SELECT key.id, stored.person_id, stored.organization_id
                FROM observation_key AS key
                JOIN read_model.projected_position AS stored
                  ON (stored.observation_id, stored.source, stored.revision) = (key.id, key.source, key.revision)
                UNION ALL
                SELECT stored.observation_id, stored.person_id, stored.organization_id
                FROM observation_key AS key
                JOIN ingestion.position_history h ON h.origin_id = key.id
                JOIN read_model.projected_position stored ON stored.observation_id = h.observation_id AND stored.source = key.source
            )
            """;
        const string legalUnitKey = ObservationKey + """
            , candidate AS MATERIALIZED (
                SELECT entry.* FROM knowledge.organization_siren AS entry
                WHERE entry.observation_id = (SELECT id FROM observation_key)
            )
            """;
        const string ballotProof = """
            SELECT proof.id, ballot.document_id, vote.locator AS detail_locator
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
              AND proof.external_id = CASE WHEN @Kind = 'vote' THEN split_part(@ObservationKey, ':', 2) ELSE @ObservationKey END
            CROSS JOIN LATERAL (
                SELECT document_id FROM read_model.parliament_ballot
                WHERE batch_id = batch.id AND observation_id = proof.id LIMIT 1
            ) AS ballot
            LEFT JOIN LATERAL (
                SELECT locator FROM read_model.parliament_vote
                WHERE @Kind = 'vote' AND batch_id = batch.id AND ballot_id = proof.id AND external_id = @ObservationKey
                  AND actor_key = split_part(batch.source, '-', 1) || ':person:' || split_part(@ObservationKey, ':', 3)
                LIMIT 1
            ) AS vote ON true
            WHERE (batch.source, batch.revision) = (@Source, @Revision)
              AND (@Kind = 'ballot' OR vote.locator IS NOT NULL)
            """;
        const string amendmentProof = """
            SELECT proof.id, amendment.document_id, author.locator AS detail_locator
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
              AND proof.external_id = CASE WHEN @Kind = 'amendment-author'
                  THEN substring(@ObservationKey FROM '^amendment-author:(.+):[^:]+:person:[^:]+$') ELSE @ObservationKey END
            CROSS JOIN LATERAL (
                SELECT document_id FROM read_model.parliament_amendment
                WHERE batch_id = batch.id AND observation_id = proof.id LIMIT 1
            ) AS amendment
            LEFT JOIN LATERAL (
                SELECT locator FROM read_model.parliament_amendment_author
                WHERE @Kind = 'amendment-author' AND batch_id = batch.id AND amendment_id = proof.id
                  AND actor_key = substring(@ObservationKey FROM '([^:]+:person:[^:]+)$') AND external_id = @ObservationKey
                LIMIT 1
            ) AS author ON true
            WHERE (batch.source, batch.revision) = (@Source, @Revision)
              AND (@Kind = 'amendment' OR author.locator IS NOT NULL)
            """;
        const string selectProof = "SELECT evidence.id, document.id AS document_id\n";
        var publication = (reference.EdgeId, reference.Kind) switch
        {
            (not null, _) => selectProof + VisibleEdge,
            (_, "ballot" or "vote") => ballotProof,
            (_, "amendment" or "amendment-author") => amendmentProof,
            (_, "public_contract") => ProcurementProof,
            (_, OfficialHolderProofKind) => OfficialHolderProof,
            (_, "lobbying_exercise" or "lobbying_activity" or "lobbying_client") => ObservationKey + "\n" + VisibleObservation +
                "\nAND read_model.source_document_typed_proof_is_public(key.id, @Kind)",
            (_, CanonicalDeclaredCollaborations.ProofKind) => DeclaredEmploymentProof,
            (_, "position") => positionKey + "\n" + selectProof + VisiblePositionProof,
            (_, "relationship") => RelationshipObservationKey + "\n" + selectProof + VisibleRelationship,
            (_, "institutional_attachment") => ObservationKey + "\n" + """
                SELECT key.id, key.document_id FROM observation_key key
                JOIN read_model.institutional_attachment a ON a.observation_id = key.id
                """,
            (_, "decision" or "interest" or "declaration") => ObservationKey + "\n" + VisibleObservation,
            _ => ObservationKey + "\n" + VisibleIdentity
        };

        async Task<DocumentaryEvidence?> ReadAsync(string allowed, ProofReference address)
        {
            var detailLocator = reference.Kind is "ballot" or "vote" or "amendment" or "amendment-author" or "public_contract"
                ? "proof.detail_locator" : "NULL::text";
            var citationLocators = reference.Kind == OfficialHolderProofKind ? "proof.citation_locators" : "NULL::text[]";
            var sql = $"""
                WITH allowed AS MATERIALIZED (
                    SELECT proof.id, proof.document_id, {detailLocator} AS detail_locator,
                           {citationLocators} AS citation_locators
                    FROM ({allowed}) AS proof
                )
                {EvidenceQuery}
                """;
            if (address.EdgeId is not { } edgeId || allowed != publication)
                return (await CanonicalDirectoryReads.ReadRowsAsync<DocumentaryEvidence>(dataSource, sql, address, token)).SingleOrDefault();

            await using var connection = await dataSource.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
            var endpoints = (await connection.QueryAsync<(Guid From, Guid To)>(new CommandDefinition("""
                SELECT from_id, to_id FROM read_model.graph_proof_key(@edgeId)
                """, new { edgeId }, transaction, cancellationToken: token))).ToArray();
            if (endpoints.Length != 1)
                return null;
            var (from, to) = endpoints[0];
            var nodes = await new GraphIdentityReads(connection, transaction, token).ResolveAsync([from, to]);
            if (!nodes.TryGetValue(from, out var origin) || !nodes.TryGetValue(to, out var destination) ||
                origin.Id == destination.Id)
                return null;
            return await connection.QuerySingleOrDefaultAsync<DocumentaryEvidence>(new CommandDefinition(
                sql, address, transaction, commandTimeout: 2, cancellationToken: token));
        }

        // A shared organization can be cited by several roles in a single
        // edition. The role supplies the document and locator for this proof.
        // Never substitute another role, the registry or a later edition.
        if (reference.SupportId is not null)
            return await ReadAsync(ObservationKey + "\n" + SupportedParticipant, reference);

        var evidence = await ReadAsync(publication, reference);
        if (evidence is null && reference.EdgeId is null && reference.Kind is "person" or "organization" or "position")
            evidence = await ReadAsync(DirectoryReference, reference);
        if (evidence is null && reference.EdgeId is null && reference.Kind is "organization" or "entity")
            evidence = await ReadAsync(DuplicateFilingProof, reference) ??
                await ReadAsync(legalUnitKey + "\n" + selectProof + VisibleLegalUnit, reference);

        if (evidence is null && (reference.EdgeId is not null || reference.Kind is "person" or "organization" or "entity" or "position"))
        {
            var release = await ReissuedEvidence.FindAsync(dataSource, reference.Source, reference.Revision,
                reference.ObservationKey, token);
            if (release is not null &&
                await ReadAsync(publication, reference with { Revision = release.CurrentRevision }) is { } current)
                return current with
                {
                    Version = release.Version,
                    CollectedAt = release.CollectedAt,
                    UpdatedAt = release.UpdatedAt
                };
        }
        return evidence;
    }

    private const string DirectoryReference = ObservationKey + """

        SELECT key.id, key.document_id
        FROM observation_key key
        JOIN ingestion.observation observation ON observation.id = key.id AND observation.kind = @Kind
        JOIN ingestion.official_hearing_affiliation_input role ON role.batch_id = observation.batch_id AND role.reference
            AND key.id IN (role.observation_id, role.holder_id, role.employer_id)
        JOIN knowledge.identity_candidate pair ON pair.claim_observation_id = role.observation_id
            AND (pair.method, pair.rule_version, pair.state) = ('official_position_affiliation', 1, 'confirmed')
        WHERE EXISTS (
            SELECT FROM read_model.official_affiliations_for_pair(pair.claimant_id, pair.subject_id) link
            WHERE (link.claim_observation_id, link.decision_observation_id) = (role.observation_id, pair.decision_observation_id))
        LIMIT 1
        """;

    private const string SupportedParticipant = """
        SELECT DISTINCT piece.support_observation_id AS id, piece.document_id
        FROM observation_key member
        JOIN knowledge.identity_candidate pair ON pair.decision_observation_id = @SupportId
            AND (pair.method, pair.rule_version, pair.state) = ('official_position_affiliation', 1, 'confirmed')
        CROSS JOIN LATERAL read_model.official_affiliation_pieces(pair.claimant_id, pair.subject_id) piece
        WHERE (piece.kind, piece.observation_id, piece.support_observation_id) = ('hearing_organization', member.id, @SupportId)
          AND piece.claim_observation_id = pair.claim_observation_id
        """;

    private const string VisibleEdge = """
        FROM read_model.graph_proof_key(@EdgeId) AS edge
        JOIN read_model.graph_proof_document AS evidence ON evidence.id IN (edge.observation_id, edge.unit_id)
        JOIN ingestion.document AS document ON (document.source, document.id) = (evidence.source, evidence.document_id)
        LEFT JOIN read_model.admitted_origin admitted ON admitted.observation_id = evidence.id
        WHERE (evidence.source, coalesce(admitted.revision, evidence.revision), evidence.external_id) =
              (@Source, @Revision, @ObservationKey)
        """;

    // Both endpoints of a registration are already verified here against their exact receipts.
    private const string VisibleLegalUnit = """
        FROM candidate AS entry
        CROSS JOIN LATERAL (
            SELECT * FROM knowledge.verified_unit AS unit
            WHERE unit.siren = entry.siren
            LIMIT 2
        ) AS unit
        JOIN knowledge.direct_organization_siren AS registered
          ON (registered.entity_id, registered.observation_id, registered.siren, registered.purpose) =
             (unit.entity_id, unit.observation_id, unit.siren, 'register')
        JOIN ingestion.document AS proof_document ON proof_document.id = registered.document_id
        JOIN ingestion.observation AS evidence ON evidence.id = entry.observation_id
        JOIN ingestion.organization_observation AS detail ON detail.observation_id = evidence.id
        JOIN ingestion.document AS document ON document.id = entry.document_id
        WHERE CASE entry.purpose
            WHEN 'registration' THEN EXISTS (
                SELECT FROM knowledge.organization_registration AS edge
                WHERE (edge.organization_id, edge.organization_observation_id, edge.siren,
                       edge.legal_unit_id, edge.legal_unit_observation_id) =
                      (entry.entity_id, entry.observation_id, entry.siren, unit.entity_id, unit.observation_id) OFFSET 0
            )
            WHEN 'identity' THEN EXISTS (
                SELECT FROM read_model.legal_unit_identity_evidence AS link
                WHERE (link.organization_id, link.organization_observation_id, link.siren,
                       link.legal_unit_id, link.legal_unit_observation_id) =
                      (entry.entity_id, entry.observation_id, entry.siren, unit.entity_id, unit.observation_id) OFFSET 0
            )
            WHEN 'register' THEN (entry.entity_id, entry.observation_id) = (unit.entity_id, unit.observation_id)
        END
        """;

    private async Task<OrganizationLegalUnit?> LegalUnitAsync(Guid? id, string? siren, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var match = await ReadLegalUnitAsync(connection, transaction, id, siren, token);
        if (match is not null)
        {
            var registrants = await ReadLobbyingOrganizationsAsync(connection, transaction, match.LegalUnit, token);
            match = match with { LegalUnit = match.LegalUnit with { LobbyingOrganizations = registrants } };
        }
        await transaction.CommitAsync(token);
        return match;
    }

    private static async Task<OrganizationLegalUnit?> ReadLegalUnitAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid? id, string? siren, CancellationToken token)
    {
        var predicate = id is not null ? "reference.entity_id = @id" :
            "reference.purpose = 'register' AND reference.siren = @siren";
        var rows = (await ReadRegistrationsAsync(connection, transaction, predicate, new { id, siren }, token)).AsList();
        if (rows.Count < 2)
            return rows.SingleOrDefault();

        // Separate filings can attest the same registered unit. Do not select
        // a representative when the registry evidence itself is ambiguous.
        var unit = rows[0].LegalUnit;
        if (rows.Any(r => r.IdentifierProof.Relation != "identity" || r.LegalUnit.EntityId != unit.EntityId ||
                r.LegalUnit.Siren != unit.Siren || r.LegalUnit.Proof.EvidenceId != unit.Proof.EvidenceId))
            return null;

        return rows.OrderByDescending(r => r.IdentifierProof.PublishedOn)
            .ThenBy(r => r.IdentifierProof.DocumentKey, StringComparer.Ordinal).First();
    }

    private static Task<IEnumerable<OrganizationLegalUnit>> ReadRegistrationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, string predicate, object parameters, CancellationToken token) =>
        connection.QueryAsync<LegalUnitRow, OrganizationIdentifierProof, OrganizationLegalUnit>(
            new CommandDefinition($"""
                WITH candidate AS MATERIALIZED (
                    SELECT reference.* FROM knowledge.organization_siren AS reference
                    WHERE {predicate}
                )
                SELECT unit.entity_id AS EntityId, unit.siren, unit.display_name AS Name,
                       unit.legal_form AS LegalForm, unit.activity_code AS ActivityCode,
                       unit.administrative_state AS AdministrativeState, unit.created_on::text AS CreatedOn, unit.closed_on::text AS ClosedOn,
                       unit.headquarters_siret AS HeadquartersSiret,
                       (SELECT coalesce(org.published_acronym, org.acronym)
                        FROM ingestion.organization_observation org WHERE org.observation_id = unit.observation_id) AS Acronym,
                       unit.observation_id AS EvidenceId,
                       unit.source, registered.revision, unit.external_id AS ObservationKey, unit.locator,
                       proof_document.producer, proof_document.external_id AS DocumentKey, proof_document.version AS DocumentVersion,
                       proof_document.url AS DocumentUrl, proof_document.sha256 AS DocumentSha256, proof_document.collected_at AS CollectedAt,
                       proof_document.title AS Document, proof_document.license,
                       entry.entity_id AS OrganizationId, detail.organization_kind AS OrganizationKind,
                       entry.registry_identifiers AS RegistryIdentifiers, evidence.id AS EvidenceId, entry.source,
                       entry.revision, evidence.external_id AS ObservationKey, evidence.locator, document.producer,
                       document.external_id AS DocumentKey, document.version AS DocumentVersion, document.url AS DocumentUrl,
                       document.sha256 AS DocumentSha256, document.collected_at AS CollectedAt,
                       evidence.document_references AS OtherReferences, detail.usage_name AS UsageName, entry.purpose AS Relation,
                       document.title AS Document, document.license, document.published_on::timestamp AS PublishedOn
                """ + "\n" + VisibleLegalUnit, parameters, transaction, commandTimeout: 2, cancellationToken: token),
            (unit, proof) => new OrganizationLegalUnit(unit.ToEntry(), proof), splitOn: "OrganizationId");

    // A public register page or publicly documented lobbying facts make a declarant's
    // activities addressable. This checks navigation after the identity has been confirmed.
    private static async Task<Declarant[]> ReadLobbyingOrganizationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, LegalUnitEntry unit, CancellationToken token) =>
        (await connection.QueryAsync<Declarant>(new CommandDefinition("""
            SELECT DISTINCT actor.entity_id AS Id, actor.display_name AS Name, actor.kind
            FROM read_model.legal_unit_identity_evidence AS link
            CROSS JOIN LATERAL (
                SELECT entity_id, observation_id, display_name, kind, source, revision
                FROM read_model.published_identity
                WHERE (entity_id, observation_id) = (link.organization_id, link.organization_observation_id)
                LIMIT 1
            ) actor
            CROSS JOIN LATERAL (
                SELECT FROM read_model.lobbying_registrant
                WHERE (organization_id, source, revision) = (actor.entity_id, actor.source, actor.revision)
                LIMIT 1
            ) registrant
            JOIN ingestion.organization_observation AS detail ON detail.observation_id = actor.observation_id
            WHERE (link.legal_unit_id, link.legal_unit_observation_id) = (@EntityId, @EvidenceId)
              AND (
                  cardinality(detail.lobbying_locators) > 0
                  OR EXISTS (SELECT FROM read_model.lobbying_exercise AS exercise
                             WHERE exercise.organization_id = actor.entity_id OFFSET 0)
                  OR EXISTS (SELECT FROM read_model.lobbying_client AS client
                             WHERE client.organization_id = actor.entity_id OFFSET 0)
                  OR EXISTS (
                      SELECT FROM read_model.position AS role
                      WHERE (role.organization_id, role.source, role.revision) =
                            (actor.entity_id, actor.source, actor.revision)
                        AND role.position_kind IN ('lobbying_representative', 'registered_management')
                        AND read_model.observation_is_published(role.observation_id) OFFSET 0
                  )
              )
            ORDER BY Name, Id
            """, new { unit.EntityId, unit.Proof.EvidenceId }, transaction, commandTimeout: 2, cancellationToken: token))).ToArray();

    private sealed record LegalUnitRow(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, string? CreatedOn, string? ClosedOn, string? HeadquartersSiret, string? Acronym,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt, string Document, string License)
    {
        public LegalUnitEntry ToEntry() => new(EntityId, Siren, Name, LegalForm, ActivityCode, AdministrativeState,
            CreatedOn, ClosedOn, EntrepriseConnector.IsSiret(HeadquartersSiret) &&
                HeadquartersSiret!.StartsWith(Siren, StringComparison.Ordinal) ? HeadquartersSiret : null, Acronym,
            new RegistrationProof(EvidenceId, Source, Revision, ObservationKey,
                Locator, Producer, DocumentKey, DocumentVersion, DocumentUrl, DocumentSha256, CollectedAt, Document, License));
    }

    private sealed record LegalUnitEntry(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, string? CreatedOn, string? ClosedOn, string? HeadquartersSiret, string? Acronym,
        RegistrationProof Proof)
    {
        public Declarant[] LobbyingOrganizations { get; init; } = [];
        // Only a checked, publicly diffusible legal unit reaches this projection.
        public string DiffusionStatus => "O";
        public string? Sector => LegalForm switch
        {
        ['7', >= '1' and <= '4', _, _] or "4110" or "4120" or "4130" or "4140" or "4150" or "4160" => "public",
            "9220" or "9230" or "9260" => "associative",
            "3205" => "international",
            "5415" or "5515" or "5615" => "mixed",
            _ => null
        };
    }

    private sealed record RegistrationProof(long EvidenceId, string Source, long Revision, string ObservationKey,
        string Locator, string Producer, string DocumentKey, string DocumentVersion, string DocumentUrl, string DocumentSha256,
        DateTime CollectedAt, [property: JsonIgnore] string Document, [property: JsonIgnore] string License)
    {
        public string? SourceReference => Reference("organization", Source, Revision, ObservationKey);
    }

    private sealed record OrganizationLegalUnit(LegalUnitEntry LegalUnit, OrganizationIdentifierProof IdentifierProof);

    private sealed record OrganizationIdentifierProof(Guid OrganizationId, string OrganizationKind, Array RegistryIdentifiers,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt, Array OtherReferences,
        string? UsageName, string Relation, [property: JsonIgnore] string Document, [property: JsonIgnore] string License,
        [property: JsonIgnore] DateTime? PublishedOn)
    {
        public string? SourceReference => Reference("organization", Source, Revision, ObservationKey);
    }

    private sealed record ProofReference(string Kind, string Source, long Revision, string ObservationKey, long? EdgeId, long? SupportId)
    {
        // Contract modifications share the parent's indexed observation and have a separate locator.
        public string ParentObservationKey
        {
            get
            {
                if (Kind != "public_contract")
                    return ObservationKey;

                var modificationSeparator = ObservationKey.LastIndexOf(":modification:", StringComparison.Ordinal);
                return modificationSeparator > 0 ? ObservationKey[..modificationSeparator] : ObservationKey;
            }
        }
    }

    private sealed record ParliamentaryFact(string Label, string Source, long Revision,
        string ObservationKey, Guid PersonId, string SourceId, Guid? ChamberId)
    {
        public string? SourceReference => Reference("position", Source, Revision, ObservationKey);
    }

    private sealed record EntityDetail(Guid Id, string Kind, string Name, string Source, string SourceId, long Revision,
        string AssertionKind, string ObservationKey, string SourceRecordId, string Locator, string? ObservedOn,
        string Producer, string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        string License, Array OtherReferences, string EvidenceKind, string IdentityState,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OrganizationKind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginalType,
        [property: JsonIgnore] string? Subtitle,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Acronym,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mission,
        [property: JsonIgnore] string? WebsiteValue,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UsageName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Array? Sectors,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Array? LobbyingCategories,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Array? FormerNames,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Array? RegistryIdentifiers,
        [property: JsonIgnore] bool? InvalidSiret, [property: JsonIgnore] Array? Locators,
        [property: JsonIgnore] DateTime CollectedAt, [property: JsonIgnore] string? PublishedOn, [property: JsonIgnore] long DocumentId,
        [property: JsonIgnore] string? ParliamentaryData)
    {
        private ParliamentaryFact[] Facts { get; } = ParliamentaryData is null
            ? [] : JsonSerializer.Deserialize<ParliamentaryFact[]>(ParliamentaryData) ?? [];

        public IEnumerable<ParliamentaryFact> DeclaredProfessions => Facts.Where(f => f.ChamberId is null);
        public IEnumerable<ParliamentaryFact> ParliamentaryMandates => Facts.Where(f => f.ChamberId is not null);

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Website => Uri.TryCreate(WebsiteValue, UriKind.Absolute, out var website) &&
            website.Scheme is ("http" or "https") && website.UserInfo.Length == 0 ? website.AbsoluteUri : null;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SourceReference => Reference(EvidenceKind, Source, Revision, ObservationKey);
    }

    private sealed record RelationshipDetail([property: JsonIgnore] long CandidateId, long? EvidenceId,
        Guid SubjectId, string SubjectName, Guid ObjectId, string ObjectName, string RelationshipType, string? ObservedOn,
        string Source, long Revision, string AssertionKind, string ObservationKey, string Locator, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences)
    {
        public string? SourceReference => Reference("relationship", Source, Revision, ObservationKey);
    }

    private sealed record InterestDetail(long? EvidenceId, string Title, string InterestKind, string Source, long? Revision,
        string ObservationKey, string DeclarationKey, string Locator, string AssertionKind, string Document, string DocumentUrl,
        string DocumentVersion, string DocumentKey, DateTime? CollectedAt, string Producer, string License, Array? OtherReferences,
        string? FiledValue, string? FiledPrecision, string DeclarationId, string DeclarationVersion,
        string? CapitalPercentage, string? ShareCount, string? ValuationEuro, string? DeclarationUrl)
    {
        public string? SourceReference => Revision is { } revision ? Reference("interest", Source, revision, ObservationKey) : null;
        public string? DeclarationReference => Revision is { } revision ? Reference("declaration", Source, revision, DeclarationKey) : null;
    }

    private sealed record DeclarationDetail(long EvidenceId, Guid PersonId, string Source, string ProviderId,
        string ProviderVersion, string DeclarationKind, string? FiledOn, string? FiledPrecision, string ObservationKey,
        string Locator, string DocumentUrl, string DocumentVersion, string DocumentSha256, string License, long Revision,
        string Producer)
    {
        public string? SourceReference => Reference("declaration", Source, Revision, ObservationKey);
    }

    private sealed record PositionDetail(long EvidenceId, Guid PersonId, Guid? OrganizationId, string Title,
        string PositionKind, string TemporalStatus, string? ObservedOn, string? EffectiveFrom, string? EffectiveTo,
        string? EffectiveFromPrecision, string? EffectiveToPrecision, bool TemporalConflict, bool? DeclaredRetained,
        string? PublishedOn, string? Sector,
        string Source, long Revision, string AssertionKind, string ObservationKey, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences, string PersonName, string? OrganizationName,
        [property: JsonIgnore] bool IsHearing, [property: JsonIgnore] string? HearingOn,
        string? EffectiveFromRaw, string? EffectiveToRaw, string? FiledOn, string? FiledPrecision, bool IsDeclarationReading,
        [property: JsonIgnore] long? DeclarationRevision, [property: JsonIgnore] string? DeclarationKey,
        [property: JsonIgnore] string? OriginalPositionKey, string? DeclarationId, string? DeclarationVersion,
        [property: JsonIgnore] string? MunicipalityCode, [property: JsonIgnore] string? MunicipalityCodeLocator,
        [property: JsonIgnore] DateTime CollectedAt,
        [property: JsonIgnore] string? MandatePeriodData, [property: JsonIgnore] string? FunctionPeriodData,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AffiliationRole)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AttestedPeriod? MandatePeriod => AttestedPeriod.FromJson(MandatePeriodData);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AttestedPeriod? FunctionPeriod => AttestedPeriod.FromJson(FunctionPeriodData);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Hearing? Hearing => IsHearing ? new(HearingOn) : null;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MunicipalMandate? MunicipalMandate { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ParliamentaryEmployer? ParliamentaryEmployer { get; init; }
        [JsonIgnore]
        public BodaccMandate? ConfirmedMandate { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CorporateMandate? CorporateMandate => ConfirmedMandate is { } mandate ? new(mandate.Siren, mandate.Notices) : null;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CorporateMandateOrganization? CorporateMandateOrganization => ConfirmedMandate?.CorporateMandateOrganization;
        public string? SourceReference => Reference("position", Source, Revision, ObservationKey);
        public string? DeclarationReference => DeclarationProofReference("declaration", Source, DeclarationRevision, DeclarationKey);
        public string? OriginalSourceReference => DeclarationProofReference("position", Source, DeclarationRevision, OriginalPositionKey);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? FactId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CareerEvidence[]? FactEvidence { get; init; }
        public string? SupportingSource => FactEvidence?.FirstOrDefault()?.Source;
        public long? SupportingRevision => FactEvidence?.FirstOrDefault()?.Revision;
        public string? SupportingObservationKey => FactEvidence?.FirstOrDefault()?.ObservationKey;
        public string? SupportingSourceReference => FactEvidence?.FirstOrDefault()?.SourceReference;
    }

    private static string? DeclarationProofReference(string kind, string source, long? revision, string? observationKey) =>
        revision is { } value && observationKey is not null ? Reference(kind, source, value, observationKey) : null;

    internal static string? Reference(string kind, string source, long revision, string observationKey, long? supportId = null)
    {
        if (!CanEncode(source, observationKey))
            return null;

        if (supportId is not null)
        {
            if (kind != "organization" || supportId <= 0)
                return null;
            kind = SupportedOrganization + supportId.Value.ToString(CultureInfo.InvariantCulture);
        }
        var key = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(observationKey));
        return FormattableString.Invariant($"pg1:{kind}:{source}:{revision}:{key}");
    }

    private sealed record DocumentaryEvidence(string Title, string Producer, string ExternalId, string Url, string Version,
        string Sha256, string License, DateTime CollectedAt, string? PublishedAt, DateTime? UpdatedAt, string? ObservedAt, string Locator,
        Array References, string AssertionKind, string? RecordUrl, string? ContextLocator, string? Excerpt, string? FiledAt,
        string? DeclarationId, string? DeclarationVersion, bool? DeclaredRetained, string? DeclaredStartDate, string? DeclaredEndDate,
        string? ElectedAt, string? SourceStatus, string? DeclaredStartDateRaw, string? DeclaredEndDateRaw,
        string? DeclaredStartDatePrecision, string? DeclaredEndDatePrecision, bool? DeclaredDateConflict, string? FiledPrecision,
        bool IsDeclaredPosition, bool IsDeclarationReading, long? DeclarationRevision, string? DeclarationKey, string? OriginalPositionKey,
        Array? Locators, string? ContextExcerpt, string? AuthorityExcerpt, string? SignatureExcerpt,
        string? MandatePeriodData, string? FunctionPeriodData, string? CorrectionHistoryData,
        DateOnly? ClosingDate, string? ClosingPrecision, string? ClosingRaw, string? ClosingLocator, string? DepositType)
    {
        public FilingClosure? Closure => ClosingDate is { } date && ClosingPrecision is { } precision &&
            ClosingRaw is { } raw && ClosingLocator is { } locator ? new(date, precision, raw, locator) : null;
        public AttestedPeriod? MandatePeriod => AttestedPeriod.FromJson(MandatePeriodData);
        public AttestedPeriod? FunctionPeriod => AttestedPeriod.FromJson(FunctionPeriodData);
        public PositionRevisionEvidence[]? CorrectionHistory => PositionRevisionEvidence.FromJson(CorrectionHistoryData);
    }
}
