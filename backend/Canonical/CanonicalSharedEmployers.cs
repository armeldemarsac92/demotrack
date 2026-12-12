using System.Data;
using System.Globalization;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalSharedEmployers(NpgsqlDataSource dataSource)
{
    private const int PositionLimit = 48;
    private const string ExportName = "demotrack-employeurs-communs";

    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/shared-employers");
        routes.MapGet("", (string? q, Guid? after, int? limit, Guid? employer, int? positionAfter, CanonicalSharedEmployers search,
            HttpContext context, CancellationToken token) => search.RespondAsync(q, after, limit, employer, positionAfter, null, context, token));
        routes.MapGet("/export", (string? q, Guid? after, int? limit, Guid? employer, int? positionAfter, string? format,
            CanonicalSharedEmployers search, HttpContext context, CancellationToken token) =>
            search.RespondAsync(q, after, limit, employer, positionAfter, format ?? "json", context, token));
    }

    private async Task<IResult> RespondAsync(string? q, Guid? after, int? limit, Guid? employer, int? positionAfter,
        string? format, HttpContext context, CancellationToken token)
    {
        if (q?.Length > 120 || limit is < 1 or > 100 || format is not (null or "csv" or "json"))
            return Results.BadRequest();
        if (positionAfter is < 0 || (employer is null && positionAfter is not null)
            || (employer is not null && after is not null))
            return Results.BadRequest();

        var query = q?.Trim() ?? "";
        var term = ObservationNames.Normalize(query);
        if (query.Length > 0 && term.Length == 0)
            return Results.BadRequest();

        var size = limit ?? 24;
        var page = await ReadPageAsync(term, after, size, employer, positionAfter ?? 0, token);
        context.Response.Headers.CacheControl = "no-store";
        if (format is null)
            return Results.Ok(page);

        if (page.Next is { } next)
            context.Response.Headers["X-Next-Cursor"] = next.ToString();

        var criteria = new { q = query, after, employer, positionAfter };
        var generatedAt = DateTimeOffset.UtcNow;
        var truncated = page.Next is not null || page.Items.Any(item => item.PositionsTruncated);
        if (format == "csv")
            return ExportCsv(page, criteria, size, generatedAt, truncated);

        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{ExportName}.json\"";
        return Results.Ok(new { criteria, generatedAt, limit = size, page.Items, page.Next, truncated });
    }

    private async Task<EmployerPage> ReadPageAsync(string term, Guid? after, int size, Guid? employerId, int positionAfter,
        CancellationToken token)
    {
        var digits = term.Replace(" ", "", StringComparison.Ordinal);
        var siren = digits.Length == 9 && digits.All(char.IsAsciiDigit) ? digits : null;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(Command("SET TRANSACTION READ ONLY", null, transaction, token));

        var rows = await connection.QueryAsync<CanonicalReads.PositionDetail, EmployerRow, (CanonicalReads.PositionDetail Position, EmployerRow Membership)>(
            Command(EmployerPageSql, new { term, siren, after, employerId, positionAfter, limit = size + 1, positionLimit = PositionLimit }, transaction, token),
            static (position, membership) => (position, membership), splitOn: "GroupId");
        var groups = rows.GroupBy(row => row.Membership.GroupId).ToArray();
        var visibleGroups = groups.Take(size).ToArray();
        var evidenceIds = visibleGroups.SelectMany(group => group.SelectMany(row => row.Membership.CorroborationIds.Cast<long>()))
            .Distinct().ToArray();
        var sources = evidenceIds.Length == 0
            ? []
            : (await connection.QueryAsync<SourceRow>(Command(SourceProofSql, new { evidenceIds }, transaction, token)))
                .ToDictionary(row => row.EvidenceId, row => row.SourceProof());
        var identityPairs = visibleGroups.SelectMany(group => group)
            .Where(row => row.Position.Source == "hatvp" && row.Position.PersonId != row.Membership.WorkerId)
            .Select(row => (Alias: row.Position.PersonId, Canonical: row.Membership.WorkerId)).Distinct().ToArray();
        var identityProofs = identityPairs.Length == 0
            ? []
            : (await connection.QueryAsync<BridgeRow>(Command(BridgeProofSql, new
            {
                aliases = identityPairs.Select(pair => pair.Alias).ToArray(),
                anchors = identityPairs.Select(pair => pair.Canonical).ToArray()
            }, transaction, token))).ToDictionary(row => (row.AliasId, row.CanonicalId), row => row.Sources());

        var items = visibleGroups.Select(group =>
        {
            var employer = group.First().Membership;
            var positions = group.Select(row => new Employment(row.Position,
                new Person(row.Membership.WorkerId, row.Membership.WorkerName, "person"),
                row.Membership.CorroborationIds.Cast<long>().Distinct().Select(id => sources[id])
                    .Concat(identityProofs.GetValueOrDefault((row.Position.PersonId, row.Membership.WorkerId)) ?? []).ToArray(),
                row.Membership.RelationType)).ToArray();
            var consumed = positionAfter + positions.Length;
            return new EmployerGroup(group.Key, new Employer(group.Key, employer.EmployerName, employer.EmployerKind,
                employer.Siren), employer.PersonCount, positions, employer.PositionCount > consumed ? consumed : null);
        }).ToArray();
        return new EmployerPage(items, groups.Length > size ? items[^1].Id : null);
    }

    private static IResult ExportCsv(EmployerPage page, object criteria, int size, DateTimeOffset generatedAt, bool truncated)
    {
        string[] columns = ["employer_id", "employer_name", "employer_kind", "siren", "person_count", "positions_truncated", "positions_next",
            "person_id", "person_name", "source_person_id", "organization_id", "organization_name", "employment_observation_id",
            "title", "relation_type", "effective_from", "effective_from_precision", "effective_to", "effective_to_precision",
            "observed_on", "published_on", "next_cursor", "evidence_role", "source", "producer", "document", "document_url",
            "document_version", "license", "assertion_kind", "locator", "observation_key"];
        var csv = SearchExport.CreateCsv(columns);
        var metadata = SearchExport.ExportMetadata(criteria, generatedAt, "canonical-shared-employers", size, truncated);
        if (page.Items.Length == 0)
            SearchExport.WriteRow(csv, "metadata", metadata, new string?[columns.Length]);

        foreach (var group in page.Items)
            foreach (var employment in group.Positions)
            {
                var role = employment.Position;
                WriteProof(new CanonicalSource(role.Source, role.Producer, role.Document, role.DocumentUrl, role.DocumentVersion,
                    role.License, role.AssertionKind, role.Locator, role.ObservationKey, role.OtherReferences), "employment");
                foreach (var proof in employment.Corroboration)
                    WriteProof(proof, "corroboration");

                void WriteProof(CanonicalSource proof, string evidenceRole) => SearchExport.WriteRow(csv, "result", metadata,
                    [group.Id.ToString(), group.Employer.Name, group.Employer.Kind, group.Employer.Siren,
                    group.PersonCount.ToString(CultureInfo.InvariantCulture), group.PositionsTruncated ? "true" : "false",
                    group.PositionsNext?.ToString(CultureInfo.InvariantCulture),
                    employment.Person.Id.ToString(), employment.Person.Name, role.PersonId.ToString(), role.OrganizationId?.ToString(),
                    role.OrganizationName, role.EvidenceId.ToString(CultureInfo.InvariantCulture), role.Title, employment.RelationType,
                    role.EffectiveFrom, role.EffectiveFromPrecision, role.EffectiveTo, role.EffectiveToPrecision, role.ObservedOn,
                    role.PublishedOn, page.Next?.ToString(), evidenceRole, proof.Source, proof.Producer, proof.Document, proof.DocumentUrl,
                    proof.DocumentVersion, proof.License, proof.AssertionKind, proof.Locator, proof.ObservationKey]);
            }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", ExportName + ".csv");
    }

    private static CommandDefinition Command(string sql, object? parameters, NpgsqlTransaction transaction, CancellationToken token) =>
        new(sql, parameters, transaction, commandTimeout: 15, cancellationToken: token);

    private const string EmployerPageSql = """
        WITH possible_employments AS MATERIALIZED (
            SELECT observation_id, person_id FROM read_model.projected_declared_parliamentary_employment
            UNION ALL
            SELECT position.observation_id, position.person_id
            FROM read_model.projected_position AS position
            JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
            WHERE detail.position_kind IN ('employment', 'parliamentary_collaboration')
        ), link_candidates AS MATERIALIZED (
            SELECT canonical_id AS id FROM knowledge.identity_link_candidate_endpoints
            UNION SELECT alias_id FROM knowledge.identity_link_candidate_endpoints
        ), worker_flags AS MATERIALIZED (
            SELECT worker.person_id, EXISTS (
                SELECT FROM read_model.career_fact AS fact
                WHERE fact.person_id = worker.person_id AND fact.institutional
            ) AS institutional
            FROM (SELECT DISTINCT person_id FROM possible_employments) AS worker
        ), eligible_workers AS MATERIALIZED (
            SELECT person_id FROM worker_flags WHERE institutional
            UNION ALL
            SELECT DISTINCT link.member_id
            FROM read_model.identity_link_neighbors(ARRAY(
                SELECT person_id FROM worker_flags
                WHERE NOT institutional AND person_id IN (SELECT id FROM link_candidates)
            ), '{}'::text[]) AS link
        ), candidates AS MATERIALIZED (
            -- Verify public employment proofs only for the selected observation keys.
            SELECT employment.* FROM read_model.shared_employment_candidate AS employment
            WHERE employment.observation_id = ANY(ARRAY(
                SELECT DISTINCT possible.observation_id FROM possible_employments AS possible
                JOIN eligible_workers AS worker USING (person_id)
            ))
        ), employer_seeds AS MATERIALIZED (
            SELECT DISTINCT employer_id AS id FROM candidates WHERE siren IS NULL
        ), parliamentarians AS MATERIALIZED (
            SELECT seed.id AS source_id, visible.entity_id AS id, visible.display_name AS name,
                   canonical.normalized_name, original.normalized_name AS source_name,
                   canonical.observation_id AS identity_observation_id
            FROM employer_seeds AS seed
            CROSS JOIN LATERAL read_model.resolve_graph_node(seed.id) AS visible
            JOIN read_model.projected_identity AS canonical ON canonical.entity_id = visible.entity_id
            JOIN read_model.projected_identity AS original ON original.entity_id = seed.id
            WHERE visible.kind = 'person' AND read_model.search_identity_is_current(seed.id)
              AND read_model.search_identity_is_current(visible.entity_id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = canonical.observation_id)
              AND (seed.id = visible.entity_id OR EXISTS (SELECT FROM ingestion.public_observation WHERE id = original.observation_id))
        ), resolved_candidates AS MATERIALIZED (
            SELECT candidate.*, employer.entity_id AS group_id,
                   employer.display_name AS employer_name, employer.kind AS employer_kind,
                   (strpos(employer.normalized_name, @term) > 0 OR strpos(candidate.employer_source_name, @term) > 0
                       OR candidate.siren = @siren::text) AS employer_matches
            FROM candidates AS candidate
            LEFT JOIN parliamentarians AS parliamentarian
                ON parliamentarian.source_id = candidate.employer_id AND candidate.siren IS NULL
            JOIN read_model.projected_identity AS employer
                ON employer.entity_id = CASE WHEN candidate.siren IS NULL THEN parliamentarian.id ELSE candidate.employer_id END
            WHERE (@after::uuid IS NULL OR employer.entity_id > @after)
              AND (@employerId::uuid IS NULL OR employer.entity_id = @employerId)
        ), shared_candidates AS MATERIALIZED (
            SELECT candidate.* FROM resolved_candidates AS candidate
            JOIN (
                -- Resolving source identities can only decrease the number of distinct workers.
                SELECT group_id FROM resolved_candidates GROUP BY group_id
                HAVING count(DISTINCT person_id) >= 2
            ) AS shared USING (group_id)
        ), worker_seeds AS MATERIALIZED (
            SELECT DISTINCT person_id AS id FROM shared_candidates AS candidate
            WHERE NOT EXISTS (SELECT FROM employer_seeds AS seed WHERE seed.id = candidate.person_id)
        ), workers AS MATERIALIZED (
            SELECT * FROM parliamentarians
            UNION ALL
            SELECT seed.id AS source_id, visible.entity_id AS id, visible.display_name AS name,
                   canonical.normalized_name, original.normalized_name AS source_name,
                   canonical.observation_id AS identity_observation_id
            FROM worker_seeds AS seed
            CROSS JOIN LATERAL read_model.resolve_graph_node(seed.id) AS visible
            JOIN read_model.projected_identity AS canonical ON canonical.entity_id = visible.entity_id
            JOIN read_model.projected_identity AS original ON original.entity_id = seed.id
            WHERE visible.kind = 'person' AND read_model.search_identity_is_current(seed.id)
              AND read_model.search_identity_is_current(visible.entity_id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = canonical.observation_id)
              AND (seed.id = visible.entity_id OR EXISTS (SELECT FROM ingestion.public_observation WHERE id = original.observation_id))
        ), employments AS MATERIALIZED (
            SELECT candidate.*, worker.id AS worker_id, worker.name AS worker_name,
                   worker.identity_observation_id AS worker_identity_observation_id,
                   (strpos(worker.normalized_name, @term) > 0 OR strpos(worker.source_name, @term) > 0) AS worker_matches
            FROM shared_candidates AS candidate
            JOIN workers AS worker ON worker.source_id = candidate.person_id
            WHERE candidate.group_id <> worker.id
        ), possible AS MATERIALIZED (
            SELECT group_id FROM employments GROUP BY group_id
            HAVING count(DISTINCT worker_id) >= 2 AND bool_or(worker_matches OR employer_matches)
        ), workforce AS (
            SELECT DISTINCT role.worker_id FROM employments AS role JOIN possible USING (group_id)
        ), qualified AS MATERIALIZED (
            SELECT workforce.worker_id, read_model.shared_employer_worker_proof(workforce.worker_id) AS responsibility
            FROM workforce
        ), proven AS MATERIALIZED (
            SELECT role.*, qualified.responsibility
            FROM employments AS role
            JOIN possible USING (group_id)
            JOIN qualified USING (worker_id)
            WHERE qualified.responsibility IS NOT NULL
        ), page AS MATERIALIZED (
            SELECT group_id, count(DISTINCT worker_id)::integer AS person_count, count(*)::integer AS position_count
            FROM proven GROUP BY group_id
            HAVING count(DISTINCT worker_id) >= 2 AND bool_or(worker_matches OR employer_matches)
            ORDER BY group_id LIMIT @limit
        ), ranked AS (
            SELECT role.*, page.person_count, page.position_count,
                   row_number() OVER (PARTITION BY role.group_id, role.worker_id
                ORDER BY role.started_on DESC NULLS LAST, role.observation_id) AS worker_occurrence
            FROM proven AS role JOIN page USING (group_id)
        ), displayed AS (
            SELECT role.*, row_number() OVER (PARTITION BY role.group_id
                ORDER BY role.worker_occurrence, role.worker_matches DESC,
                         role.started_on DESC NULLS LAST, role.observation_id) AS position_rank
            FROM ranked AS role
        ), position AS (
            SELECT projected.observation_id, projected.person_id, projected.organization_id, detail.title,
                   detail.position_kind, detail.temporal_status, proof.observed_on,
                   role.started_on AS effective_from, role.ended_on AS effective_to,
                   role.started_precision AS effective_from_precision, role.ended_precision AS effective_to_precision,
                   detail.temporal_conflict, detail.declared_retained, projected.source, projected.revision, proof.assertion_kind,
                   proof.external_id, proof.locator, proof.document_references, projected.document_id,
                   role.employer_person_id, role.employer_position_observation_id, role.group_id, role.worker_id,
                   role.worker_name, role.worker_matches, role.worker_occurrence, role.employer_name, role.employer_kind,
                   role.siren, role.person_count, role.position_count, role.relation_type,
                   role.corroboration_ids || ARRAY[role.worker_identity_observation_id, role.responsibility] AS corroboration_ids
            FROM displayed AS role
            JOIN read_model.projected_position AS projected ON projected.observation_id = role.observation_id
            JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
            JOIN ingestion.observation AS proof ON proof.id = role.observation_id
            WHERE role.position_rank > @positionAfter AND role.position_rank <= @positionAfter::bigint + @positionLimit
        )
        """ + "\n" + CanonicalReads.PositionEvidenceFields + """

        , position.group_id AS GroupId, position.worker_id AS WorkerId, position.worker_name AS WorkerName,
          position.employer_name AS EmployerName, position.employer_kind AS EmployerKind, position.siren,
          position.person_count AS PersonCount, position.position_count AS PositionCount,
          position.relation_type AS RelationType, position.corroboration_ids AS CorroborationIds
        FROM position
        """ + "\n" + CanonicalReads.PositionEvidenceJoins + """

        ORDER BY position.group_id, position.worker_occurrence, position.worker_matches DESC,
                 position.effective_from DESC NULLS LAST, position.observation_id
        """;

    private const string SourceProofSql = """
        SELECT proof.id AS EvidenceId, batch.source, document.producer, document.title AS Document,
               document.url AS DocumentUrl, document.version AS DocumentVersion, document.license,
               proof.assertion_kind AS AssertionKind, proof.locator, proof.external_id AS ObservationKey,
               proof.document_references AS OtherReferences
        FROM unnest(@evidenceIds::bigint[]) AS selected(id)
        JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = selected.id LIMIT 1) AS proof ON true
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (batch.source, coalesce(linked.document_id, batch.document_id))
        """;

    private const string BridgeProofSql = """
        SELECT request.alias_id AS AliasId, request.canonical_id AS CanonicalId, proof.reference_id AS ReferenceId,
               index_doc.producer, index_doc.license, index_doc.title AS IndexDocument, index_doc.url AS IndexUrl,
               index_doc.version AS IndexVersion, proof.index_locator AS IndexLocator,
               xml_doc.title AS XmlDocument, proof.xml_url AS XmlUrl, xml_doc.version AS XmlVersion,
               proof.xml_document_key AS XmlKey, proof.xml_uuid_locator || ' · ' || proof.xml_version_locator AS XmlLocator
        FROM unnest(@aliases::uuid[], @anchors::uuid[]) AS request(alias_id, canonical_id)
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.hatvp_parliament_identity_proof
            WHERE (alias_id, canonical_id) = (request.alias_id, request.canonical_id)
            ORDER BY proved_at DESC, reference_id LIMIT 1
        ) AS proof
        JOIN ingestion.document AS index_doc ON index_doc.id = proof.index_document_id
        JOIN ingestion.document AS xml_doc ON xml_doc.id = proof.xml_document_id
        """;

    private sealed record BridgeRow(Guid AliasId, Guid CanonicalId, string ReferenceId, string Producer, string License,
        string IndexDocument, string IndexUrl, string IndexVersion, string IndexLocator,
        string XmlDocument, string XmlUrl, string XmlVersion, string XmlKey, string XmlLocator)
    {
        public CanonicalSource[] Sources() =>
        [
            new("hatvp-parliament-proofs", Producer, IndexDocument, IndexUrl, IndexVersion, License,
                "official_record", IndexLocator, ReferenceId, Array.Empty<string>()),
            new("hatvp-parliament-proofs", Producer, XmlDocument, XmlUrl, XmlVersion, License,
                "declaration", XmlLocator, XmlKey, Array.Empty<string>())
        ];
    }

    private sealed record SourceRow(long EvidenceId, string Source, string Producer, string Document, string DocumentUrl,
        string DocumentVersion, string License, string AssertionKind, string Locator, string ObservationKey, Array OtherReferences)
    {
        public CanonicalSource SourceProof() =>
            new(Source, Producer, Document, DocumentUrl, DocumentVersion, License, AssertionKind, Locator, ObservationKey, OtherReferences);
    }

    private sealed record EmployerRow(Guid GroupId, Guid WorkerId, string WorkerName, string EmployerName, string EmployerKind,
        string? Siren, int PersonCount, int PositionCount, string RelationType, Array CorroborationIds);
    private sealed record CanonicalSource(string Source, string Producer, string Document, string DocumentUrl,
        string DocumentVersion, string License, string AssertionKind, string Locator, string ObservationKey, Array OtherReferences);
    private sealed record Person(Guid Id, string Name, string Kind);
    private sealed record Employer(Guid Id, string Name, string Kind, string? Siren);
    private sealed record Employment(CanonicalReads.PositionDetail Position, Person Person, CanonicalSource[] Corroboration, string RelationType);
    private sealed record EmployerGroup(Guid Id, Employer Employer, int PersonCount, Employment[] Positions, int? PositionsNext)
    {
        public bool PositionsTruncated => PositionsNext.HasValue;
    }
    private sealed record EmployerPage(EmployerGroup[] Items, Guid? Next);
}
