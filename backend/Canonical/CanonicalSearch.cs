using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalSearch(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical/search");
        routes.MapGet("", ([AsParameters] SearchQuery query, CanonicalSearch search, HttpContext context, CancellationToken token) =>
            search.RespondAsync(query, null, context, token)).CacheOutput(CanonicalOutputCache.Policy);
        routes.MapGet("/export", ([AsParameters] SearchQuery query, string? format, CanonicalSearch search,
            HttpContext context, CancellationToken token) => search.RespondAsync(query, format ?? "json", context, token));
        routes.MapGet("/organization", (string? identity, CanonicalSearch search, CancellationToken token) =>
            search.ResolveOrganizationEndpointAsync(identity, token));
    }

    private async Task<IResult> ResolveOrganizationEndpointAsync(string? identity, CancellationToken token)
    {
        if (!ValidIdentity(identity))
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        var organization = await ResolveOrganizationAsync(connection, null, identity!, token);
        return organization is null ? Results.NotFound() : Results.Ok(organization);
    }

    private async Task<IResult> RespondAsync(SearchQuery query, string? format, HttpContext context, CancellationToken token)
    {
        var size = query.Limit ?? (format is null ? 24 : 250);
        if (format is not (null or "csv" or "json") || !query.IsValid(size, format is null ? 100 : 1000))
            return Results.BadRequest();

        var queryText = query.Q?.Trim();
        var nameTerms = SearchTerms(queryText);
        if (!string.IsNullOrEmpty(queryText) && nameTerms is null)
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(Command("SET TRANSACTION READ ONLY", null, transaction, token));

        SearchEntity? organization = null;
        if (query.OrganizationId is { } identity)
        {
            organization = await ResolveOrganizationAsync(connection, transaction, identity, token);
            if (organization is null)
                return Results.NotFound();
        }

        var page = await ReadPageAsync(connection, transaction, query, queryText, nameTerms, organization?.Id, size, token);
        context.Response.Headers.CacheControl = "no-store";
        if (format is null)
            return Results.Ok(page);

        if (page.Next is { } next)
            context.Response.Headers["X-Next-Cursor"] = next.ToString();

        var criteria = new
        {
            q = queryText, query.Kind, query.Career, query.Mode, organizationId = organization?.Id,
            query.Source, query.Sector, query.RoleKind, query.ProofNature, query.FromYear, query.ToYear, query.After
        };
        var generatedAt = DateTimeOffset.UtcNow;
        if (format == "csv")
            return ExportCsv(page, criteria, size, generatedAt);

        context.Response.Headers.ContentDisposition = "attachment; filename=\"demotrack-recherche.json\"";
        return Results.Ok(new { criteria, generatedAt, limit = size, page.Items, page.Next, truncated = page.Next is not null });
    }

    private static async Task<SearchPage> ReadPageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SearchQuery query, string? queryText, string? nameTerms, Guid? organizationId, int size, CancellationToken token)
    {
        var sql = query.Mode switch
        {
            "public-contracts" => ContractMatches,
            not null => LobbyingMatches,
            _ => query.Career is null ? EntityMatches : CareerMatches
        };
        var role = query.RoleKind == "mandate" || (query.ProofNature == "parliamentary-record" && query.RoleKind is null)
            ? "parliamentary_mandate" : query.RoleKind;
        var proof = query.ProofNature is "observed" or "parliamentary-record" ? "official_record" : query.ProofNature;
        var parameters = new
        {
            Terms = nameTerms, RegistryNumber = RegistryNumber(queryText), query.Kind, query.Mode, query.Career,
            query.Source, Role = role, query.Sector, Proof = proof, Organization = organizationId,
            FromDate = query.FromYear is int from ? new DateOnly(from, 1, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            ToDate = query.ToYear is int to ? new DateOnly(to, 12, 31).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            query.After, Limit = size + 1
        };
        var candidates = (await connection.QueryAsync<SearchCandidate>(Command(sql, parameters, transaction, token))).AsList();
        var rows = candidates.Take(size).ToArray();
        var proofs = await ReadProofsAsync(connection, transaction, rows, token);
        var positions = await ReadPositionsAsync(connection, transaction, rows, query.Career, token);

        var items = new List<SearchHit>(rows.Length);
        foreach (var row in rows)
        {
            var roles = row.PositionIds?.Where(positions.ContainsKey).Select(id => positions[id]).ToArray() ?? [];
            if (row.PositionIds is { Length: > 0 } ids && roles.Length != ids.Length)
                continue;

            if (row.MatchId is not { } matchId)
            {
                items.Add(new SearchHit(row.Id, row.Kind, row.Name, roles, []));
            }
            else if (proofs.TryGetValue(matchId, out var match))
            {
                items.Add(new SearchHit(row.Id, row.Kind, row.Name, roles,
                    [match with { Label = row.Label ?? row.Name, Locator = row.Locator ?? match.Locator }]));
            }
        }

        return new SearchPage(items, candidates.Count > size ? rows[^1].Id : null);
    }

    private static async Task<Dictionary<long, MatchProof>> ReadProofsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SearchCandidate[] rows, CancellationToken token)
    {
        var ids = rows.Where(row => row.MatchId.HasValue).Select(row => row.MatchId.GetValueOrDefault()).Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        var proofs = await connection.QueryAsync<MatchProof>(Command(FactProof, new { ids }, transaction, token));
        return proofs.ToDictionary(proof => proof.EvidenceId);
    }

    private static async Task<Dictionary<long, CanonicalReads.PositionDetail>> ReadPositionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, SearchCandidate[] rows, string? careerMode, CancellationToken token)
    {
        var ids = rows.SelectMany(row => row.PositionIds ?? []).Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        var roles = (await connection.QueryAsync<CanonicalReads.PositionDetail>(Command(PositionProof, new { ids }, transaction, token))).AsList();
        // These modes verify each returned position in the same repeatable-read transaction.
        // Cabinet results may take a documented shortcut with different publication checks.
        var proofsChecked = careerMode is "institutional" or "mixed" or "public-to-private"
            or "private-to-public" or "collaboration-to-lobbying";
        var sectorQuery = proofsChecked ? """
            SELECT observation_id AS EvidenceId, sector, uses_notices AS UsesNotices
            FROM read_model.career_position_sector_value
            WHERE observation_id = ANY(@ids)
            """ : """
            SELECT visible.observation_id AS EvidenceId, visible.sector,
                   (visible.sector = 'private' AND fact.documented_sector = 'unknown') AS UsesNotices
            FROM read_model.career_position_sector AS visible
            JOIN read_model.career_fact AS fact USING (observation_id)
            WHERE visible.observation_id = ANY(@ids)
            """;
        var sectors = (await connection.QueryAsync<PositionSector>(Command(sectorQuery, new { ids }, transaction, token))).AsList();
        var sectorByPosition = sectors.ToDictionary(row => row.EvidenceId, row => row.Sector);
        var sectorProofs = sectors.Where(row => row.UsesNotices).Select(row => row.EvidenceId).ToHashSet();
        await CanonicalPositionFactReads.AttachAsync(connection, transaction, roles, token, sectorProofs);
        return roles.ToDictionary(row => row.EvidenceId, row => row with
        {
            Sector = sectorByPosition.GetValueOrDefault(row.EvidenceId)
        });
    }

    private static async Task<SearchEntity?> ResolveOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string identity, CancellationToken token)
    {
        var rows = (await connection.QueryAsync<SearchEntity>(Command(OrganizationIdentity,
            new { identity, id = Guid.TryParse(identity, out var uuid) ? uuid : (Guid?)null }, transaction, token))).AsList();
        return rows.Count == 1 ? rows[0] : null;
    }

    private static CommandDefinition Command(string sql, object? args, NpgsqlTransaction? transaction, CancellationToken token) =>
        new(sql, args, transaction, commandTimeout: 15, cancellationToken: token);

    private static bool ValidIdentity(string? identity) => identity is { Length: > 0 and <= 200 } &&
        identity.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or ' ');

    private static bool ValidKey(string? key) => key is null || key is { Length: > 0 and <= 80 } &&
        key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static string? SearchTerms(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return null;

        var words = ObservationNames.Normalize(input).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? null : string.Join(" & ", words.Distinct(StringComparer.Ordinal).Select(word => word + ":*"));
    }

    private static string? RegistryNumber(string? input) =>
        input is { Length: 9 or 14 } && input.All(char.IsAsciiDigit) ? input : null;

    private static IResult ExportCsv(SearchPage page, object criteria, int size, DateTimeOffset generatedAt)
    {
        string[] columns = ["entity_id", "kind", "name", "fact", "position_kind", "sector", "organization_id", "organization_name",
            "employer_person_id", "employer_person_name", "effective_from", "effective_from_precision", "effective_to", "effective_to_precision",
            "observed_on", "temporal_conflict", "source", "assertion_kind", "observation_key", "document_url", "document_version", "document_sha256", "locator",
            "declared_domains", "declared_client_id_type", "declared_client_id", "former_client", "published_on", "sector_source_urls", "next_cursor",
            "fact_id", "fact_evidence", "affiliation_hearing_on"];
        var csv = SearchExport.CreateCsv(columns);
        var metadata = SearchExport.ExportMetadata(criteria, generatedAt, "canonical-search", size, page.Next is not null);
        if (page.Items.Count == 0)
        {
            var values = new string?[columns.Length];
            values[Array.IndexOf(columns, "next_cursor")] = page.Next?.ToString();
            SearchExport.WriteRow(csv, "metadata", metadata, values);
        }

        foreach (var item in page.Items)
        {
            foreach (var role in item.Positions)
            {
                SearchExport.WriteRow(csv, "result", metadata, [item.Id.ToString(), item.Kind, item.Name, role.Title,
                    role.PositionKind, role.Sector, role.OrganizationId?.ToString(), role.OrganizationName, role.EmployerPersonId?.ToString(),
                    role.EmployerPersonName, role.EffectiveFrom, role.EffectiveFromPrecision, role.EffectiveTo, role.EffectiveToPrecision,
                    role.ObservedOn, role.TemporalConflict ? "true" : "false", role.Source, role.AssertionKind, role.ObservationKey,
                    role.DocumentUrl, role.DocumentVersion, role.DocumentSha256, role.Locator,
                    null, null, null, null, role.PublishedOn, role.SectorEvidence is null ? null : System.Text.Json.JsonSerializer.Serialize(
                        role.SectorEvidence.Select(notice => notice.RecordUrl)), page.Next?.ToString(),
                    role.FactId?.ToString(CultureInfo.InvariantCulture), role.FactEvidence is null ? null :
                        JsonSerializer.Serialize(role.FactEvidence, JsonSerializerOptions.Web), role.AffiliationHearingOn]);
            }

            foreach (var proof in item.MatchedFacts)
            {
                SearchExport.WriteRow(csv, "result", metadata, [item.Id.ToString(), item.Kind, item.Name, proof.Label,
                    null, null, null, null, null, null, null, null, null, null, proof.ObservedOn, null, proof.Source,
                    proof.AssertionKind, proof.ObservationKey, proof.DocumentUrl, proof.DocumentVersion, proof.DocumentSha256,
                    proof.Locator, proof.Domains is null ? null : System.Text.Json.JsonSerializer.Serialize(proof.Domains),
                    proof.ClientIdentifierType, proof.ClientIdentifier,
                    proof.FormerClient switch { true => "true", false => "false", _ => null }, proof.PublishedOn, null, page.Next?.ToString(),
                    null, null, null]);
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-recherche.csv");
    }

    private const string EntityMatches = """
        SELECT matches.*
        FROM (
            SELECT DISTINCT ON (visible.entity_id)
                   visible.entity_id AS Id, visible.kind, visible.display_name AS Name,
                   CASE WHEN candidate.kind = 'organization'
                       AND candidate.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
                       THEN read_model.biography_organization_proof(candidate.observation_id)
                       ELSE candidate.observation_id END AS MatchId, candidate.display_name AS Label
            FROM read_model.projected_identity AS candidate
            CROSS JOIN LATERAL read_model.resolve_graph_node(candidate.entity_id) AS visible
            WHERE read_model.search_identity_is_current(candidate.entity_id)
              AND read_model.search_identity_is_current(visible.entity_id)
              AND (@Kind::text IS NULL OR candidate.kind = @Kind)
              AND (@Source::text IS NULL OR candidate.source = @Source)
              AND (@After::uuid IS NULL OR visible.entity_id > @After)
              AND (@Terms::text IS NULL OR to_tsvector('simple', candidate.normalized_name) @@ to_tsquery('simple', @Terms)
                   OR (@RegistryNumber::text IS NOT NULL AND EXISTS (
                       SELECT FROM ingestion.organization_observation AS exact
                       WHERE exact.observation_id = candidate.observation_id AND exact.invalid_siret IS NOT TRUE
                         AND exact.registry_identifiers && ARRAY['siren:' || @RegistryNumber, 'siret:' || @RegistryNumber]
                   )))
            ORDER BY visible.entity_id, (candidate.entity_id = visible.entity_id) DESC, candidate.entity_id
            LIMIT @Limit
        ) AS matches
        ORDER BY matches.Id
        """;

    private const string CareerMatches = """
        SELECT hit.person_id AS Id, 'person' AS Kind, person.display_name AS Name, hit.position_ids AS PositionIds
        FROM read_model.search_careers(@Career, @Terms, @Source, @Role, @Sector, @Proof, @Organization,
            @FromDate::date, @ToDate::date, @After, @Limit) AS hit
        JOIN read_model.projected_identity AS person ON person.entity_id = hit.person_id
        ORDER BY hit.person_id
        """;

    private const string LobbyingMatches = """
        SELECT hit.organization_id AS Id, 'organization' AS Kind, identity.display_name AS Name,
               hit.observation_id AS MatchId, hit.label
        FROM read_model.search_lobbying(@Mode, @Terms, @After, @Limit) AS hit
        JOIN read_model.projected_identity AS identity ON identity.entity_id = hit.organization_id
        ORDER BY hit.organization_id
        """;

    private const string ContractMatches = """
        SELECT hit.organization_id AS Id, 'organization' AS Kind, identity.display_name AS Name,
               hit.observation_id AS MatchId, hit.label, hit.locator
        FROM read_model.search_contract_organizations(@Terms, @RegistryNumber, @After, @Limit) AS hit
        JOIN read_model.projected_identity AS identity ON identity.entity_id = hit.organization_id
        ORDER BY hit.organization_id
        """;

    private const string OrganizationIdentity = """
        SELECT DISTINCT visible.entity_id AS Id, visible.kind, visible.display_name AS Name
        FROM read_model.projected_identity AS candidate
        CROSS JOIN LATERAL read_model.resolve_graph_node(candidate.entity_id) AS visible
        WHERE candidate.kind = 'organization'
          AND read_model.search_identity_is_current(candidate.entity_id)
          AND read_model.search_identity_is_current(visible.entity_id)
          AND ((@id::uuid IS NOT NULL AND candidate.entity_id = @id)
               OR (@id::uuid IS NULL AND candidate.source_entity_id = @identity))
        LIMIT 2
        """;

    private const string FactProof = """
        SELECT proof.id AS EvidenceId, NULL::text AS Label, batch.source, batch.revision,
               proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               coalesce(role.locator, proof.locator) AS Locator,
               CASE WHEN activity.observation_id IS NULL THEN proof.observed_on::text END AS ObservedOn,
               proof.document_references AS OtherReferences,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.license,
               activity.domains, client.identifier_type AS ClientIdentifierType, client.identifier AS ClientIdentifier,
               client.is_former AS FormerClient, activity.publication_value AS PublishedOn
        FROM unnest(@ids::bigint[]) AS selected(id)
        JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = selected.id LIMIT 1) AS proof ON true
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        LEFT JOIN LATERAL (
            SELECT visible.locator
            FROM read_model.projected_identity AS identity
            JOIN read_model.projected_position AS candidate ON candidate.organization_id = identity.entity_id
            JOIN ingestion.public_observation AS visible ON visible.id = candidate.observation_id
            WHERE batch.source = 'hatvp' AND proof.kind = 'organization' AND identity.observation_id = proof.id
              AND candidate.source = batch.source AND candidate.document_id = batch.document_id
              AND candidate.source_record_id = proof.source_record_id
            ORDER BY candidate.observation_id LIMIT 1
        ) AS role ON true
        LEFT JOIN ingestion.lobbying_activity_observation AS activity ON activity.observation_id = proof.id
        LEFT JOIN ingestion.lobbying_client_observation AS client ON client.observation_id = proof.id
        """;

    private const string PositionProof = CanonicalReads.PositionEvidenceFields + "\n" + """
        FROM (
            -- The career query already verified these exact facts in the same read snapshot.
            SELECT projected.observation_id, projected.person_id, projected.organization_id, detail.title,
                   detail.position_kind, detail.temporal_status, proof.observed_on, detail.effective_from, detail.effective_to,
                   coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
                       AS effective_from_precision,
                   coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
                       AS effective_to_precision,
                   detail.temporal_conflict, detail.declared_retained, projected.source, projected.revision, proof.assertion_kind,
                   proof.external_id, proof.locator, proof.document_references, projected.document_id,
                   projected.employer_person_id, projected.employer_position_observation_id
            FROM unnest(@ids::bigint[]) AS selected(id)
            JOIN read_model.projected_position AS projected ON projected.observation_id = selected.id
            JOIN ingestion.position_observation AS detail ON detail.observation_id = selected.id
            JOIN ingestion.observation AS proof ON proof.id = selected.id
        ) AS position
        """ + "\n" + CanonicalReads.PositionEvidenceJoins;

    private sealed class SearchQuery
    {
        public string? Q { get; init; }
        public string? Kind { get; init; }
        public string? Career { get; init; }
        public string? Mode { get; init; }
        public string? OrganizationId { get; init; }
        public string? Source { get; init; }
        public string? Sector { get; init; }
        public string? RoleKind { get; init; }
        public string? ProofNature { get; init; }
        public int? FromYear { get; init; }
        public int? ToYear { get; init; }
        public Guid? After { get; init; }
        public int? Limit { get; init; }

        public bool IsValid(int size, int maxSize) => size > 0 && size <= maxSize && Q?.Length is not > 120 &&
            Kind is (null or "person" or "organization") &&
            Career is (null or "mixed" or "public-to-private" or "private-to-public" or "institutional" or "cabinet-to-lobbying" or "collaboration-to-lobbying") &&
            Mode is (null or "public-contracts" or "lobbying-topic" or "lobbying-client") &&
            (Mode is null || (Career is null && Kind is not "person" && Source is null)) &&
            (Career is null || Kind is not "organization") &&
            (OrganizationId is null || (Career is not null && ValidIdentity(OrganizationId))) &&
            ValidKey(Source) && ValidKey(Sector) && ValidKey(RoleKind) && ValidKey(ProofNature) &&
            FromYear is not (< 1000 or > 9999) && ToYear is not (< 1000 or > 9999) && !(FromYear > ToYear) &&
            (Career is not null || (Sector is null && RoleKind is null && ProofNature is null && FromYear is null && ToYear is null));
    }

    private sealed class SearchCandidate
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public long[]? PositionIds { get; set; }
        public long? MatchId { get; set; }
        public string? Label { get; set; }
        public string? Locator { get; set; }
    }

    private sealed record SearchEntity(Guid Id, string Kind, string Name);
    private sealed record PositionSector(long EvidenceId, string Sector, bool UsesNotices);
    private sealed record SearchPage(IReadOnlyList<SearchHit> Items, Guid? Next);
    private sealed record SearchHit(Guid Id, string Kind, string Name, CanonicalReads.PositionDetail[] Positions, MatchProof[] MatchedFacts);
    private sealed record MatchProof(long EvidenceId, string? Label, string Source, long Revision, string AssertionKind,
        string ObservationKey, string Locator, string? ObservedOn, Array OtherReferences, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array? Domains, string? ClientIdentifierType, string? ClientIdentifier, bool? FormerClient, string? PublishedOn);
}
