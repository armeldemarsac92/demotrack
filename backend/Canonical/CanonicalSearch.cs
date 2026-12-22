using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalSearch
{
    public static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        app.MapGet("/api/search", ([AsParameters] Query query, NpgsqlDataSource dataSource, HttpContext context,
            CancellationToken token) => SearchAsync(dataSource, context, query, true, token));
        app.MapGet("/api/persons", (NpgsqlDataSource dataSource, HttpContext context, int? page, int? pageSize, CancellationToken token) =>
            SearchAsync(dataSource, context, new Query(null, "person", null, null, null, page, pageSize, null), true, token));
        app.MapGet("/api/organizations", OrganizationsAsync);
        canonical.MapGet("/search", ([AsParameters] Query query, NpgsqlDataSource dataSource, HttpContext context,
            CancellationToken token) => SearchAsync(dataSource, context, query, false, token));
    }

    internal sealed record Query(string? Q, string? Kind, string? Source, Guid? After, int? Limit, int? Page, int? PageSize,
        string? Mode, string? Career = null, string? OrganizationId = null, string? Sector = null,
        string? RoleKind = null, string? ProofNature = null, int? FromYear = null, int? ToYear = null);

    private static async Task<IResult> OrganizationsAsync(NpgsqlDataSource dataSource, HttpContext context, bool? roots,
        int? page, int? pageSize, string? source, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (source is not (null or "dila" or "hatvp"))
            return Results.BadRequest(new { message = "Recherche ou type invalide." });

        if (roots is not true)
            return await SearchAsync(dataSource, context,
                new Query(null, "organization", source, null, null, page, pageSize, null), true, token);

        var pageNumber = page ?? 1;
        var size = pageSize ?? 25;
        if (pageNumber is < 1 or > 2000 || size is < 1 or > 100)
            return Results.BadRequest(new { message = "Pagination invalide." });

        if (source == "hatvp")
            return LegacyResults([], pageNumber, size, false);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
        var hits = await CanonicalDirectoryReads.ReadOrganizationRootIdsAsync(connection, transaction,
            (pageNumber - 1) * size, size + 1, token);
        var ids = hits.Take(size).ToArray();
        var rows = await ReadMatchesAsync(connection, transaction, ids, ids, true, token);
        await transaction.CommitAsync(token);
        return LegacyResults(rows.Select(LegacyMatch), pageNumber, size, hits.Length > size);
    }

    private static async Task<IResult> SearchAsync(NpgsqlDataSource dataSource, HttpContext context, Query query,
        bool legacy, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var size = legacy ? query.PageSize ?? 25 : query.Limit ?? 24;
        var page = query.Page ?? 1;
        var text = query.Q?.Trim() ?? "";
        var needle = ObservationNames.Normalize(text);
        var organizationMode = !legacy && query.Mode is ("lobbying-topic" or "lobbying-client" or "public-contracts");
        if (size is < 1 or > 100 || page is < 1 or > 2000)
            return Results.BadRequest(new { message = "Pagination invalide." });
        if (query.Q?.Length > 120 || text.Length > 0 && needle.Length == 0 ||
            query.Kind is not (null or "person" or "organization") ||
            query.Source is { } source && (source.Length is < 1 or > 80 ||
                source.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) ||
            query.After is not null && (legacy || query.Page is not null) ||
            context.Request.Query.ContainsKey("mode") && !organizationMode ||
            organizationMode && (query.Kind == "person" || query.Source is not null || query.Page is not null || query.PageSize is not null) ||
            query.Career is not (null or "mixed" or "private-to-public" or "public-to-private" or "institutional" or
                "cabinet-to-lobbying" or "collaboration-to-lobbying") ||
            query.Career is not null && (query.Kind == "organization" || organizationMode) ||
            query.Career is null && (query.OrganizationId is not null || query.Sector is not null || query.RoleKind is not null ||
                query.ProofNature is not null || query.FromYear is not null || query.ToYear is not null) ||
            query.OrganizationId is not null && !CanonicalReads.ValidCareerOrganization(query.OrganizationId) ||
            query.Sector is not (null or "public" or "private") ||
            !ValidFilter(query.RoleKind) || !ValidFilter(query.ProofNature) ||
            query.FromYear is < 1000 or > 9999 || query.ToYear is < 1000 or > 9999 || query.FromYear > query.ToYear)
            return Results.BadRequest(new { message = "Recherche ou type invalide." });

        var terms = needle.Length == 0 ? null :
            string.Join(" & ", needle.Split(' ').Distinct(StringComparer.Ordinal).Select(word => word + ":*"));
        var number = text.Length is 9 or 14 && text.All(char.IsAsciiDigit) ? text : null;
        if (query.Career is not null)
            return await CanonicalReads.SearchCareerAsync(dataSource, query, needle, terms, page, size, legacy, token);
        if (organizationMode)
            return await SearchOrganizationsAsync(dataSource, query, terms, number, size, token);

        var skip = (page - 1) * size;
        var args = new { query.Kind, query.Source, query.After, needle, terms, number, legacy, take = skip + size + 1, skip };
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        CommandDefinition Command(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, commandTimeout: 15, cancellationToken: token);

        await connection.ExecuteAsync(Command("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan"));
        // Walk old numbered links without loading a proof or a subtitle for each skipped hit.
        var includeParties = legacy && query.Kind != "person" && (query.Source is null ||
            await connection.QuerySingleAsync<bool>(Command("""
                SELECT EXISTS (
                    SELECT FROM ingestion.batch AS batch WHERE batch.source = @Source
                      AND EXISTS (SELECT FROM ingestion.public_contract_observation WHERE batch_id = batch.id)
                )
                """, new { query.Source })));
        await connection.ExecuteAsync(Command("DECLARE hits NO SCROLL CURSOR FOR " + SearchSql(legacy, includeParties), args));
        for (var remaining = skip; remaining > 0; remaining -= 2000)
            await connection.ExecuteAsync(Command(FormattableString.Invariant($"MOVE FORWARD {Math.Min(remaining, 2000)} FROM hits")));

        var hits = (await connection.QueryAsync<(Guid? Id, Guid? Matched, string? Party)>(Command(
            FormattableString.Invariant($"FETCH FORWARD {size + 1} FROM hits")))).AsList();
        var identities = hits.Take(size).Where(hit => hit.Party is null).ToArray();
        var rows = await ReadMatchesAsync(connection, transaction, identities.Select(hit => hit.Id!.Value).ToArray(),
            identities.Select(hit => hit.Matched!.Value).ToArray(), legacy, token);

        var hasMore = hits.Count > size;
        if (legacy)
        {
            var keys = hits.Take(size).Select(hit => hit.Party).OfType<string>().ToArray();
            if (keys.Length == 0)
                return LegacyResults(rows.Select(LegacyMatch), page, size, hasMore);

            var parties = (await CanonicalProcurementReads.ReadPartiesAsync(connection, transaction, keys, token, query.Source))
                .ToDictionary(party => party.Id);
            var results = rows.ToDictionary(row => row.Id, LegacyMatch);
            return LegacyResults(hits.Take(size).Select(hit => hit.Party is { } key
                ? parties[key] : results[hit.Id!.Value]), page, size, hasMore);
        }
        await transaction.CommitAsync(token);

        return SearchResults(rows, hasMore ? hits[size - 1].Id : null);
    }

    private static Task<IEnumerable<Match>> ReadMatchesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] ids, Guid[] matches, bool legacy, CancellationToken token) =>
        connection.QueryAsync<Match>(new CommandDefinition(Details, new { ids, matches, legacy }, transaction,
            commandTimeout: 15, cancellationToken: token));

    private static object LegacyMatch(Match row) => new
    {
        row.Id,
        row.Kind,
        row.Name,
        row.Subtitle,
        sources = new[] { row.Evidence }
    };

    private static IResult LegacyResults(IEnumerable<object> items, int page, int pageSize, bool hasMore) =>
        Results.Ok(new { items, page, pageSize, hasMore });

    private static async Task<IResult> SearchOrganizationsAsync(NpgsqlDataSource dataSource, Query query, string? terms,
        string? number, int size, CancellationToken token)
    {
        var rows = query.Mode == "public-contracts"
            ? await CanonicalDirectoryReads.ReadRowsAsync<Match>(dataSource, ContractMatches, new
            {
                terms = number is null ? terms : null,
                siren = number?[..9],
                siret = number is { Length: 14 } ? number : null,
                query.After,
                limit = size + 1
            }, token)
            : await CanonicalDirectoryReads.ReadRowsAsync<Match>(dataSource,
                LobbyingSql(terms is not null, query.Mode == "lobbying-client"),
                new { terms, number, query.After, limit = size + 1 }, token);
        return SearchResults(rows.Take(size), rows.Count > size ? rows[size - 1].Id : null);
    }

    private static IResult SearchResults(IEnumerable<Match> rows, Guid? next) =>
        Results.Ok(new
        {
            items = rows.Select(row => new
            {
                row.Id,
                row.Kind,
                row.Name,
                positions = Array.Empty<object>(),
                matchedFacts = new[] { row.Fact }
            }),
            next
        });

    private static bool ValidFilter(string? value) => value is null || value is { Length: > 0 and <= 80 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private sealed record Match(Guid Id, string Kind, string Name, string Label, string Source, long Revision,
        string ProofKind, long EvidenceId, string AssertionKind, string ObservationKey, string Locator, string? ObservedOn,
        Array OtherReferences, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, string License, string? PublishedOn, DateTime CollectedAt,
        string? Subtitle, string? RecordUrl, Array? Domains, string? ClientIdentifierType,
        string? ClientIdentifier, bool? FormerClient, string? ContractKey, string? VersionKey)
    {
        private string? Reference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);
        public object Fact => new
        {
            EvidenceId,
            Label,
            Source,
            Revision,
            AssertionKind,
            ObservationKey,
            Locator,
            ObservedOn,
            OtherReferences,
            Producer,
            Document,
            DocumentUrl,
            DocumentKey,
            DocumentVersion,
            DocumentSha256,
            License,
            PublishedOn,
            CollectedAt,
            RecordUrl,
            Domains,
            ClientIdentifierType,
            ClientIdentifier,
            FormerClient,
            ContractKey,
            VersionKey,
            sourceReference = Reference
        };

        public object Evidence => new
        {
            id = Reference ?? ObservationKey,
            publicReference = Reference is not null,
            Producer,
            dataset = Source,
            title = Document,
            externalId = DocumentKey,
            ObservationKey,
            url = DocumentUrl,
            version = DocumentVersion,
            License,
            CollectedAt,
            publishedAt = PublishedOn,
            observedAt = ObservedOn,
            Locator,
            RecordUrl,
            references = RecordUrl is null ? OtherReferences : Array.Empty<string>(),
            nature = CanonicalReads.EvidenceNature(AssertionKind)
        };
    }

    private static string LobbyingSql(bool hasTerms, bool clients)
    {
        var kind = clients ? CanonicalLobbyingReads.ClientKind : CanonicalLobbyingReads.ActivityKind;
        var label = clients ? "client_name" : "subject";
        var hitFields = clients
            ? "NULL::text[] AS Domains, NULL::text AS PublishedOn, detail.identifier_type AS ClientIdentifierType, " +
              "detail.identifier AS ClientIdentifier, detail.is_former AS FormerClient"
            : "detail.domains, detail.published_at::date::text AS PublishedOn, NULL::text AS ClientIdentifierType, " +
              "NULL::text AS ClientIdentifier, NULL::boolean AS FormerClient";
        var observedOn = clients ? "proof.observed_on::text" : "NULL::text";
        // The text index narrows the registrant keys before we check visibility.
        var candidates = hasTerms ? $$"""
            candidates AS MATERIALIZED (
                SELECT DISTINCT detail.batch_id, detail.organization_key
                FROM ingestion.{{kind}}_observation AS detail
                WHERE detail.search_vector @@ to_tsquery('simple', @terms)
                  AND EXISTS (
                      SELECT FROM knowledge.source_projection AS published
                      JOIN ingestion.batch AS batch USING (source, revision)
                      WHERE batch.id = detail.batch_id
                  )
            ),
            """ : "";
        var onlyMatching = hasTerms ? "JOIN candidates USING (batch_id, organization_key)" : "";
        var matchingDetail = hasTerms ? "AND detail.search_vector @@ to_tsquery('simple', @terms)" : "";
        return $$"""
            WITH {{candidates}} page AS MATERIALIZED (
                SELECT registrant.organization_id AS id, registrant.source, registrant.revision, registrant.document_id,
                       hit.*
                FROM read_model.lobbying_registrant AS registrant
                {{onlyMatching}}
                CROSS JOIN LATERAL (
                    SELECT detail.observation_id, detail.external_id, detail.locator, detail.assertion_kind,
                           detail.{{label}} AS Label, {{hitFields}}
                    FROM read_model.{{kind}} AS detail
                    WHERE detail.organization_id = registrant.organization_id
                      AND (detail.batch_id, detail.organization_key) = (registrant.batch_id, registrant.organization_key)
                      {{matchingDetail}}
                    ORDER BY detail.observation_id LIMIT 1
                ) AS hit
                WHERE @after::uuid IS NULL OR registrant.organization_id > @after
                ORDER BY registrant.organization_id LIMIT @limit
            )
            SELECT page.id, identity.kind, identity.display_name AS Name, page.Label, page.source, page.revision,
                   '{{kind}}' AS ProofKind, page.observation_id AS EvidenceId,
                   page.assertion_kind AS AssertionKind, page.external_id AS ObservationKey,
                   page.locator, {{observedOn}} AS ObservedOn, proof.document_references AS OtherReferences,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
                   document.license, page.PublishedOn, document.collected_at AS CollectedAt,
                   NULL::text AS Subtitle, NULL::text AS RecordUrl, page.domains,
                   page.ClientIdentifierType, page.ClientIdentifier, page.FormerClient,
                   NULL::text AS ContractKey, NULL::text AS VersionKey
            FROM page
            JOIN read_model.projected_identity AS identity ON identity.entity_id = page.id
            JOIN ingestion.observation AS proof ON proof.id = page.observation_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, page.document_id)
            ORDER BY page.id
            """;
    }

    // Filter the ordered candidates before opening the current public evidence for each match.
    private const string ContractMatches = """
        WITH candidates AS (
            SELECT identity.entity_id, identity.observation_id, identity.kind, identity.display_name,
                   lookup.siren, coalesce(@siret::text, lookup.siret) AS siret
            FROM ingestion.organization_lookup_number lookup
            JOIN read_model.projected_identity identity USING (observation_id)
            WHERE identity.kind = 'organization' AND (@after::uuid IS NULL OR identity.entity_id > @after)
              AND (@siren::text IS NULL OR lookup.siren = @siren)
              AND (@siret::text IS NULL OR lookup.siret IS NULL OR lookup.siret = @siret)
              AND (@terms::text IS NULL OR to_tsvector('simple', identity.normalized_name) @@ to_tsquery('simple', @terms))
              AND CASE WHEN coalesce(@siret::text, lookup.siret) IS NULL
                    THEN EXISTS (SELECT FROM ingestion.public_contract_party WHERE siren = lookup.siren)
                    ELSE EXISTS (SELECT FROM ingestion.public_contract_party WHERE siret = coalesce(@siret::text, lookup.siret)) END
            ORDER BY identity.entity_id OFFSET 0
        )
        SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name,
               CASE hit.role WHEN 'buyer' THEN 'Acheteur' ELSE 'Titulaire' END || ' · ' ||
                   coalesce(nullif(market.subject, ''), 'Marché public') AS Label,
               document.source, market.revision, 'public_contract' AS ProofKind, proof.id AS EvidenceId,
               proof.assertion_kind AS AssertionKind, hit.observation_key AS ObservationKey,
               hit.locator, proof.observed_on::text AS ObservedOn, proof.document_references AS OtherReferences,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
               document.license, market.publication_date::text AS PublishedOn, document.collected_at AS CollectedAt,
               NULL::text AS Subtitle, NULL::text AS RecordUrl, NULL::text[] AS Domains, NULL::text AS ClientIdentifierType,
               NULL::text AS ClientIdentifier, NULL::boolean AS FormerClient,
               market.contract_key AS ContractKey, market.version_key AS VersionKey
        FROM candidates AS identity
        CROSS JOIN LATERAL (
            SELECT FROM read_model.published_identity visible
            WHERE (visible.entity_id, visible.observation_id) = (identity.entity_id, identity.observation_id) LIMIT 1
        ) pub
        CROSS JOIN LATERAL (
            SELECT visible.*
            FROM (
                SELECT * FROM ingestion.public_contract_party WHERE identity.siret IS NULL AND siren = identity.siren
                UNION ALL
                SELECT * FROM ingestion.public_contract_party WHERE siret = identity.siret
            ) AS party
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_party
                WHERE (observation_id, party_ordinal) = (party.observation_id, party.party_ordinal)
                  AND siren IS NOT NULL LIMIT 1
            ) AS visible
            WHERE party.identifier_valid
            ORDER BY party.contract_key, party.version_key, party.observation_id, party.party_ordinal LIMIT 1
        ) AS hit
        JOIN ingestion.observation AS proof ON proof.id = hit.observation_id
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.public_contract_evidence WHERE observation_id = proof.id LIMIT 1
        ) AS market
        JOIN ingestion.document AS document ON document.id = market.document_id
        ORDER BY identity.entity_id LIMIT @limit
        """;

    // Sort candidate IDs before resolving them. A public alias contributes the
    // proof that matched the query, even when the displayed name is different.
    // Declared contract identifiers retain the address supplied by the publisher. Apply the same proof check
    // as on the party page, in order, before counting a result for a numbered link.
    private const string DeclaredParties = """
        UNION ALL
        SELECT NULL::uuid, NULL::uuid, party.identifier_key,
               CASE WHEN lower(identifier) = @needle THEN 0
                    WHEN starts_with(lower(identifier), @needle) THEN 1 ELSE 2 END,
               lower(identifier)
        FROM ingestion.public_contract_party AS party
        JOIN ingestion.batch AS batch ON batch.id = party.batch_id
        WHERE strpos(lower(identifier), @needle) > 0 AND (@source::text IS NULL OR batch.source = @source)
        GROUP BY identifier_key, identifier
        """;

    private const string PartyIsPublic = """
        UNION ALL
        SELECT proof.observation_id
        FROM (SELECT hit.party AS key, @source::text AS source) AS requested
        CROSS JOIN LATERAL (
        """ + "\n" + CanonicalProcurementReads.PartyProof + """

        ) AS proof
        WHERE hit.party IS NOT NULL
        """;

    private static string SearchSql(bool legacy, bool includeParties)
    {
        var order = legacy ? "priority, sort_name, " : "";
        return $$"""
            WITH current_revision AS MATERIALIZED (
                SELECT source, revision FROM read_model.directory_current_revision
            ), registrations AS MATERIALIZED (
                SELECT observation_id, entity_id FROM read_model.legal_unit_directory
            ), aliases AS MATERIALIZED (
                SELECT alias_id, canonical_id FROM read_model.search_alias
            ), alternatives AS MATERIALIZED (
                SELECT detail.observation_id
                FROM ingestion.organization_observation AS detail
                WHERE @terms::text IS NOT NULL AND (detail.published_acronym IS NOT NULL OR detail.acronym IS NOT NULL
                       OR detail.usage_name IS NOT NULL OR cardinality(detail.former_names) > 0)
                  AND EXISTS (
                      SELECT FROM unnest(detail.former_names || ARRAY[detail.acronym, detail.published_acronym, detail.usage_name]) AS extra(label)
                      CROSS JOIN LATERAL (SELECT read_model.search_label(extra.label) AS normalized OFFSET 0) AS alias
                      WHERE strpos(alias.normalized, @needle) > 0
                         OR to_tsvector('simple', alias.normalized) @@ to_tsquery('simple', @terms)
                  )
                UNION ALL
                SELECT observation_id FROM ingestion.organization_observation
                WHERE @number::text IS NOT NULL AND invalid_siret IS NOT TRUE
                  AND registry_identifiers && ARRAY['siren:' || @number, 'siret:' || @number]
                UNION ALL
                SELECT detail.observation_id FROM ingestion.legal_unit_observation AS unit
                JOIN ingestion.organization_observation AS detail USING (batch_id)
                WHERE unit.headquarters_siret = @number AND unit.outcome = 'checked'
                  AND detail.invalid_siret IS NOT TRUE AND detail.registry_identifiers = ARRAY['siren:' || unit.siren]
            ), matches AS MATERIALIZED (
                SELECT entry.entity_id
                FROM read_model.projected_identity AS entry
                WHERE (@kind::text IS NULL OR entry.kind = @kind) AND (@source::text IS NULL OR entry.source = @source)
                  AND (((entry.source, entry.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE
                       OR entry.entity_id IN (SELECT entity_id FROM registrations))
                  AND (@terms::text IS NULL OR strpos(entry.normalized_name, @needle) > 0
                       OR to_tsvector('simple', entry.normalized_name) @@ to_tsquery('simple', @terms)
                       OR entry.observation_id IN (SELECT observation_id FROM alternatives))
            ), candidates AS (
                SELECT entity_id AS id, entity_id AS matched FROM matches
                UNION ALL
                SELECT alias.canonical_id, alias.alias_id FROM aliases AS alias
                JOIN matches ON matches.entity_id = alias.alias_id WHERE alias.canonical_id <> alias.alias_id
            ), names AS (
                SELECT candidate.*, NULL::text AS party,
                       CASE WHEN @legacy AND target.normalized_name = @needle THEN 0
                            WHEN @legacy AND starts_with(target.normalized_name, @needle) THEN 1 ELSE 2 END AS priority,
                       CASE WHEN @legacy THEN target.normalized_name ELSE '' END AS sort_name
                FROM candidates AS candidate
                LEFT JOIN read_model.projected_identity AS target ON @legacy AND target.entity_id = candidate.id
                WHERE (@after::uuid IS NULL OR candidate.id > @after)
                {{(includeParties ? DeclaredParties : "")}}
            ), ordered AS (
                SELECT * FROM names AS candidate
                ORDER BY {{order}}candidate.id, candidate.party, (candidate.id = candidate.matched) DESC, candidate.matched
                OFFSET 0
            )
            SELECT DISTINCT ON ({{order}}hit.id, hit.party) hit.id, hit.matched, hit.party
            FROM ordered AS hit
            CROSS JOIN LATERAL (
                SELECT entry.observation_id
                FROM read_model.projected_identity AS entry
                JOIN read_model.projected_identity AS target ON target.entity_id = hit.id AND target.kind = entry.kind
                WHERE entry.entity_id = hit.matched
                  AND (target.entity_id = entry.entity_id OR target.observation_id IN (SELECT observation_id FROM registrations)
                        OR ((target.source, target.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE)
                  AND (entry.observation_id IN (SELECT observation_id FROM registrations)
                       OR ((entry.source, entry.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE)
                  AND CASE WHEN entry.entity_id IN (SELECT alias_id FROM aliases) THEN
                        CASE WHEN entry.kind = 'organization' THEN EXISTS (
                            SELECT FROM LATERAL (
                                SELECT anchor_id FROM read_model.graph_organization_anchor
                                WHERE requested_id = entry.entity_id OFFSET 0
                            ) anchor
                            WHERE EXISTS (
                                SELECT FROM read_model.published_identity item
                                WHERE item.entity_id = ANY(ARRAY[entry.entity_id, anchor.anchor_id])
                                HAVING bool_or(item.entity_id = entry.entity_id)
                                    AND hit.id = CASE WHEN bool_or(item.entity_id = anchor.anchor_id)
                                                      THEN anchor.anchor_id ELSE entry.entity_id END
                            )
                        ) ELSE EXISTS (
                            SELECT FROM read_model.resolve_public_graph_node(CASE WHEN entry.kind = 'person' THEN entry.entity_id END) AS resolved
                            WHERE resolved.entity_id = hit.id
                        ) END
                      WHEN {{Knowledge.DirectoryVisibility.IsLegalUnit}} THEN
                          entry.observation_id IN (SELECT observation_id FROM registrations)
                      ELSE read_model.directory_source_proof_is_public(entry) END
                  AND EXISTS (
                      SELECT FROM ingestion.public_observation AS proof WHERE proof.id = entry.observation_id
                        AND NOT EXISTS (
                            SELECT FROM ingestion.observation_document AS linked
                            JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                            WHERE linked.observation_id = proof.id OFFSET 0
                        ) OFFSET 0
                  )
                {{(includeParties ? PartyIsPublic : "")}}
                LIMIT 1
            ) AS fact
            {{(includeParties ? "" : "WHERE @skip = 0 OR (SELECT count(*) FROM matches) > @skip")}}
            ORDER BY {{order}}hit.id, hit.party, (hit.id = hit.matched) DESC, hit.matched
            LIMIT @take
            """;
    }

    private const string Details = $$"""
        WITH page AS (
            SELECT selected.id, selected.matched, selected.ord, target.kind, target.display_name AS name
            FROM unnest(@ids::uuid[], @matches::uuid[]) WITH ORDINALITY AS selected(id, matched, ord)
            JOIN read_model.projected_identity AS target ON target.entity_id = selected.id
        )
        SELECT page.id, page.kind, page.name, entry.display_name AS label,
               entry.source, coalesce(retained.revision, proof_batch.revision) AS revision,
               proof.kind AS ProofKind, proof.id AS EvidenceId, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, proof.observed_on::text AS ObservedOn, proof.document_references AS OtherReferences,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
               document.license, document.published_on::text AS PublishedOn, document.collected_at AS CollectedAt,
               CASE WHEN page.kind = 'organization' THEN {{CanonicalDirectoryReads.OrganizationSubtitle}}
                    WHEN @legacy THEN coalesce(role.title, read_model.directory_decision_subtitle(page.matched)) END AS Subtitle,
               CASE WHEN organization.organization_kind IN ('administrative_service', 'directory_group')
                    AND cardinality(proof.document_references) = 1 THEN proof.document_references[1] END AS RecordUrl,
               NULL::text[] AS Domains, NULL::text AS ClientIdentifierType, NULL::text AS ClientIdentifier,
               NULL::boolean AS FormerClient, NULL::text AS ContractKey, NULL::text AS VersionKey
        FROM page
        JOIN read_model.projected_identity AS entry ON entry.entity_id = page.matched
        """ + "\n" + CanonicalReads.EntryEvidence + "\n" + """
        LEFT JOIN ingestion.organization_observation AS organization ON organization.observation_id = entry.observation_id
        LEFT JOIN LATERAL (
            SELECT position.title
            FROM read_model.position AS position
            WHERE @legacy AND page.kind = 'person' AND position.person_id = page.matched
              AND ((position.source, position.revision) IN (SELECT source, revision FROM read_model.directory_current_revision)) IS TRUE
            ORDER BY position.effective_from DESC NULLS LAST, position.observation_id LIMIT 1
        ) AS role ON true
        ORDER BY page.ord
        """;
}
