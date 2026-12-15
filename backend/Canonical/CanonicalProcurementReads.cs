using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalProcurementReads
{
    private const string ProofKind = "public_contract";

    public static void Map(WebApplication app, RouteGroupBuilder routes)
    {
        routes.MapGet("/contracts", async (string? identifierType, string? identifier, string? role, string? after,
            int? limit, NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!ValidPage(after, limit) || !ValidRole(role) || !ValidIdentifier(identifierType, identifier))
            {
                return Results.BadRequest();
            }

            return await BrowseAsync(dataSource, identifierType, identifier, role, after, limit ?? 25, token);
        });

        routes.MapGet("/entities/{id:guid}/contracts", async (Guid id, string? role, string? after, string? contractKey, int? limit,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!ValidPage(after, limit) || !ValidRole(role) || (contractKey is not null && (after is not null || !ValidKey(contractKey))))
            {
                return Results.BadRequest();
            }

            return await BrowseOrganizationAsync(dataSource, id, role, after, contractKey, limit ?? 25, token);
        });

        routes.MapGet("/contracts/{key}", async (string key, string? after, int? limit,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!ValidKey(key) || !ValidPage(after, limit))
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            return await ReadPageAsync<ContractRow, string>(dataSource, ContractVersions, "ContractKey",
                new { key, after = after ?? "", limit = size + 1 }, size, row => row.VersionKey, token);
        });

        routes.MapGet("/contracts/{key}/versions/{version}/evidence",
            async (string key, string version, long? after, int? limit, NpgsqlDataSource dataSource,
                CancellationToken token) =>
        {
            if (!ValidKey(key) || !ValidKey(version) || after is < 1 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            return await ReadPageAsync<ContractRow, long?>(dataSource, VersionEvidence, "ContractKey",
                new { key, version, after = after ?? 0, limit = size + 1 }, size, row => row.EvidenceId, token);
        });

        routes.MapGet("/contracts/{key}/versions/{version}/parties",
            (string key, string version, string? after, int? limit, NpgsqlDataSource dataSource,
                CancellationToken token) => ReadChildrenAsync<PartyRow>(dataSource, VersionParties, key, version,
                after, limit, row => ChildCursor(row.EvidenceId, row.Ordinal), token));

        routes.MapGet("/contracts/{key}/versions/{version}/modifications",
            (string key, string version, string? after, int? limit, NpgsqlDataSource dataSource,
                CancellationToken token) => ReadChildrenAsync<ModificationRow>(dataSource, VersionModifications, key, version,
                after, limit, row => ChildCursor(row.EvidenceId, row.Ordinal), token));

        app.MapGet("/api/organizations/{id}/contracts", (string id, int? page, int? pageSize, HttpResponse response,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return ReadLegacyAsync(dataSource, CanonicalReads.DecodeProfileId(id), page ?? 1, pageSize ?? 25, token);
        });
    }

    private static bool ValidKey(string key) => key.Length <= 512 && !string.IsNullOrWhiteSpace(key) && !key.Contains('\0');

    private static bool ValidPage(string? after, int? limit) =>
        (after is null || ValidKey(after)) && limit is not (< 1 or > 100);

    private static bool ValidRole(string? role) => role is null or "buyer" or "holder";

    private static bool ValidIdentifier(string? type, string? identifier) => type switch
    {
        null => identifier is null,
        "SIREN" => EntrepriseConnector.IsSiren(identifier),
        "SIRET" => EntrepriseConnector.IsSiret(identifier),
        _ => false
    };

    private static string ChildCursor(long evidenceId, int ordinal) =>
        FormattableString.Invariant($"{evidenceId}:{ordinal}");

    private static bool TryChildCursor(string? cursor, out long evidenceId, out int ordinal)
    {
        evidenceId = 0;
        ordinal = -1;
        if (cursor is null)
        {
            return true;
        }

        var separator = cursor.IndexOf(':');
        return cursor.Length <= 30 && separator > 0
            && long.TryParse(cursor.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out evidenceId)
            && int.TryParse(cursor.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ordinal)
            && evidenceId > 0 && ordinal >= 0;
    }

    private static async Task<IResult> ReadChildrenAsync<T>(NpgsqlDataSource dataSource, string sql, string key, string version, string? after, int? limit,
        Func<T, string> cursor, CancellationToken token) where T : class
    {
        if (!ValidKey(key) || !ValidKey(version) || limit is < 1 or > 100
            || !TryChildCursor(after, out var afterEvidence, out var afterOrdinal))
        {
            return Results.BadRequest();
        }

        var size = limit ?? 25;
        return await ReadPageAsync(dataSource, sql, "EvidenceId", new { key, version, afterEvidence, afterOrdinal, limit = size + 1 },
            size, cursor, token);
    }

    private static async Task<IResult> BrowseOrganizationAsync(NpgsqlDataSource dataSource, Guid id, string? role, string? after, string? contractKey, int size,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var evidence = await OrganizationEvidenceAsync(connection, transaction, id, token);
        if (evidence is null)
        {
            return Results.NotFound();
        }

        var (type, identifier) = OrganizationIdentifier(evidence);
        if (identifier is null)
        {
            return Results.Ok(new { items = Array.Empty<ContractRow>(), next = (string?)null });
        }

        var match = new
        {
            IdentifierType = type,
            Identifier = identifier,
            evidence.EntityId,
            evidence.Source,
            evidence.EvidenceId,
            evidence.Locator,
            evidence.DocumentKey,
            evidence.DocumentUrl
        };
        return await BrowseAsync(connection, transaction, type, identifier, role, after, size, token, match, contractKey);
    }

    internal sealed record PartyProfile(string Id, string Name, string Subtitle, string? Siren, string? Siret, object[] Sources)
    {
        public string Kind => "organization";
    }

    internal static async Task<PartyProfile?> ReadPartyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string key, CancellationToken token) =>
        key.StartsWith("decp:organization:", StringComparison.Ordinal)
            ? (await ReadPartiesAsync(connection, transaction, [key], token)).SingleOrDefault()
            : null;

    internal static Task<IEnumerable<PartyProfile>> ReadPartiesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] keys, CancellationToken token) =>
        connection.QueryAsync<ContractRow, PartyRow, PartyProfile>(
            Command(PartyProfiles, new { keys }, transaction, token), (terms, party) =>
                new PartyProfile(party.IdentifierKey, party.Identifier, party.Siren is not null ? "Identifiant juridique publié" :
                    (!party.IdentifierValid && party.IdentifierType is "SIREN" or "SIRET") ? "Identifiant déclaré DECP (clé invalide)" : "Identifiant déclaré DECP",
                    party.Siren, party.Siret, [terms.LegacySource(party.Locator, party.SourceReference, "procurement-identifier")]),
            splitOn: "EvidenceId");

    internal const string PartyProof = """
        SELECT party.*
        FROM (
            SELECT DISTINCT batch_id
            FROM ingestion.public_contract_party
            WHERE identifier_key = requested.key
        ) AS edition
        JOIN ingestion.batch AS batch ON batch.id = edition.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        CROSS JOIN LATERAL (
            SELECT visible.*
            FROM ingestion.public_contract_party AS candidate
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_party
                WHERE (observation_id, party_ordinal) = (candidate.observation_id, candidate.party_ordinal) LIMIT 1
            ) AS visible
            WHERE candidate.identifier_key = requested.key AND candidate.batch_id = edition.batch_id
            ORDER BY candidate.observation_id, candidate.party_ordinal LIMIT 1
        ) AS party
        ORDER BY party.siren IS NOT NULL DESC, document.provider_updated_at DESC NULLS LAST,
                 document.collected_at DESC, document.id DESC
        LIMIT 1
        """;

    private const string PartyProfiles = "SELECT " + ContractFields + ContractDocumentFields + NoMatchFields + ", " + PartyFields + """

        FROM unnest(@keys) AS requested(key)
        CROSS JOIN LATERAL (
        """ + "\n" + PartyProof + """

        ) AS party
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
        ) AS evidence
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        """;

    private static async Task<IResult> ReadLegacyAsync(NpgsqlDataSource dataSource, string id, int page, int size, CancellationToken token)
    {
        if (!CanonicalReads.ValidProfileId(id))
            return Results.BadRequest(new { message = "Identifiant invalide." });
        if (page is < 1 or > 2000 || size is < 1 or > 100)
            return Results.BadRequest(new { message = "Pagination invalide." });

        const string prefix = "canonical:organization:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var party = await ReadPartyAsync(connection, transaction, key, token);
        var organizationId = party is not null ? (Guid?)null : Guid.TryParse(key, out var guid) ? guid :
            await connection.QuerySingleAsync<Guid?>(Command(LegacyOrganizationId, new { key }, transaction, token));
        var organization = organizationId is { } entityId
            ? await OrganizationEvidenceAsync(connection, transaction, entityId, token) : null;
        if (organization is null && party is null)
            return Results.NotFound();

        // A declared party keeps its own links even without a verified legal identifier.
        // A SIREN, unlike a SIRET, also includes establishments of the same legal unit.
        (string? type, string? identifier) = organization is not null ? OrganizationIdentifier(organization) :
            party is { Siren: { } siren, Siret: null } ? ("SIREN", siren) : (null, key);
        if (identifier is null)
            return LegacyPage([], page, size, false);
        var column = type switch { "SIREN" => "siren", "SIRET" => "siret", _ => "identifier_key" };

        var sql = LegacyVersions.Replace("@identifier_column@", column, StringComparison.Ordinal);
        // Count only visible versions. A numbered link may skip thousands of contracts.
        await connection.ExecuteAsync(Command("SET LOCAL jit = off; DECLARE versions NO SCROLL CURSOR FOR " + sql,
            new { identifier, directKey = party?.Id }, transaction, token));
        for (var skip = (page - 1) * size; skip > 0; skip -= 200)
            await connection.ExecuteAsync(Command(FormattableString.Invariant($"MOVE FORWARD {Math.Min(skip, 200)} FROM versions"),
                null, transaction, token));
        var matches = (await connection.QueryAsync<LegacyVersion>(Command(
            FormattableString.Invariant($"FETCH FORWARD {size + 1} FROM versions"), null, transaction, token))).AsList();
        if (matches.Count == 0)
            return LegacyPage([], page, size, false);

        var selected = matches.Take(size).ToArray();
        using var details = await connection.QueryMultipleAsync(Command(LegacyDetails,
            new { contracts = selected.Select(row => row.ContractKey).ToArray(), versions = selected.Select(row => row.VersionKey).ToArray() },
            transaction, token));
        var evidence = (await details.ReadAsync<ContractRow>()).ToLookup(row => row.VersionKey);
        var parties = (await details.ReadAsync<PartyRow>()).ToLookup(row => row.EvidenceId);
        var modifications = (await details.ReadAsync<ModificationRow>()).ToLookup(row => row.EvidenceId);
        var items = selected.Select(version => LegacyItem(version, evidence[version.VersionKey], parties, modifications)).ToArray();
        return LegacyPage(items, page, size, matches.Count > size);
    }

    private static IResult LegacyPage(object[] items, int page, int size, bool hasMore) =>
        Results.Ok(new { items, page, pageSize = size, hasMore });

    private static object LegacyItem(LegacyVersion version, IEnumerable<ContractRow> evidence,
        ILookup<long, PartyRow> parties, ILookup<long, ModificationRow> modifications)
    {
        var occurrences = evidence.ToDictionary(row => row.EvidenceId);
        var terms = occurrences.Values.First();
        var publishedParties = occurrences.Keys.SelectMany(id => parties[id]).ToLookup(row => (row.Role, row.ModificationKey));
        object[] Sources(IEnumerable<PartyRow> rows) => rows.Select(row =>
            occurrences[row.EvidenceId].LegacySource(row.Locator, row.SourceReference)).ToArray();

        object[] Suppliers(string? modificationKey) => publishedParties[("holder", modificationKey)]
            .GroupBy(row => row.IdentifierKey).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group =>
            {
                var party = group.First();
                return (object)new { id = group.Key, party.Identifier, party.IdentifierType, sources = Sources(group) };
            }).ToArray();

        var changes = occurrences.Keys.SelectMany(id => modifications[id]).GroupBy(row => row.ModificationKey)
            .Select(group =>
            {
                var change = group.First();
                return new
                {
                    id = change.ModificationKey,
                    change.Number,
                    change.NotificationDate,
                    change.PublicationDate,
                    amount = change.Amount?.ToString(CultureInfo.InvariantCulture),
                    change.DurationMonths,
                    change.DateConflict,
                    suppliers = Suppliers(change.ModificationKey),
                    sources = group.Select(row => occurrences[row.EvidenceId].LegacySource(row.Locator, row.SourceReference))
                };
            }).OrderBy(change => change.Number).ThenBy(change => change.id, StringComparer.Ordinal);

        return new
        {
            id = terms.VersionKey,
            contractId = terms.ContractKey,
            terms.MarketId,
            terms.Provider,
            terms.Nature,
            @object = terms.Subject,
            terms.Cpv,
            terms.Procedure,
            terms.NotificationDate,
            terms.PublicationDate,
            amount = terms.Amount?.ToString(CultureInfo.InvariantCulture),
            terms.DurationMonths,
            terms.DateConflict,
            roles = version.Roles.Split(','),
            buyer = new
            {
                id = "decp:organization:siret:" + terms.BuyerSiret,
                identifier = terms.BuyerSiret,
                identifierType = "SIRET",
                sources = Sources(publishedParties[("buyer", null)])
            },
            suppliers = Suppliers(null),
            modifications = changes,
            sources = occurrences.Values.Select(row => row.LegacySource(row.Locator, row.SourceReference))
        };
    }

    private static async Task<OrganizationEvidence?> OrganizationEvidenceAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        Task<OrganizationEvidence?> ReadAsync(Guid entityId) => connection.QuerySingleOrDefaultAsync<OrganizationEvidence>(
            Command(FindOrganizationEvidence, new { id = entityId }, transaction, token));

        var evidence = await ReadAsync(id);
        if (evidence is not { OrganizationKind: "declared_municipality", InvalidSiret: not true, RegistryIdentifiers.Length: 0 })
            return evidence;

        // A mandate can point to the register. The SIREN proof belongs to that legal unit, not to the declaration.
        var unit = await connection.QuerySingleAsync<Guid?>(Command("""
            SELECT CASE WHEN count(DISTINCT legal_unit_id) = 1 THEN (array_agg(legal_unit_id))[1] END
            FROM read_model.hatvp_municipal_mandate WHERE organization_id = @id
            """, new { id }, transaction, token));
        return unit.HasValue ? await ReadAsync(unit.Value) ?? evidence : evidence;
    }

    private static (string? Type, string? Identifier) OrganizationIdentifier(OrganizationEvidence evidence)
    {
        if (evidence.InvalidSiret == true)
        {
            return (null, null);
        }

        var sirets = RegistryValues(evidence.RegistryIdentifiers, "siret:");
        if (evidence.OrganizationKind != "legal_unit" && sirets.Length > 0)
        {
            return sirets is [var siret] && EntrepriseConnector.IsSiret(siret) ? ("SIRET", siret) : (null, null);
        }

        var sirens = RegistryValues(evidence.RegistryIdentifiers, "siren:");
        return sirens is [var siren] && EntrepriseConnector.IsSiren(siren) ? ("SIREN", siren) : (null, null);
    }

    private static string[] RegistryValues(Array identifiers, string prefix) =>
        identifiers.OfType<string>().Where(identifier => identifier.StartsWith(prefix, StringComparison.Ordinal))
            .Select(identifier => identifier[prefix.Length..]).Distinct(StringComparer.Ordinal).ToArray();

    private static async Task<IResult> BrowseAsync(NpgsqlDataSource dataSource, string? identifierType, string? identifier, string? role, string? after,
        int size, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        return await BrowseAsync(connection, transaction, identifierType, identifier, role, after, size, token);
    }

    private static async Task<IResult> BrowseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string? identifierType, string? identifier, string? role, string? after, int size, CancellationToken token,
        object? match = null, string? contractKey = null)
    {
        var sql = identifierType switch
        {
            "SIREN" => BrowseSiren,
            "SIRET" => BrowseSiret,
            _ => BrowseContracts
        };
        await connection.ExecuteAsync(Command("SET LOCAL jit = off", null, transaction, token));
        var rows = (await connection.QueryAsync<ContractRow>(Command(sql,
            new { identifier, role, after = after ?? "", contractKey, limit = size + 1 }, transaction, token))).AsList();
        return Results.Ok(new
        {
            items = rows.Take(size),
            next = rows.Count > size ? rows[size - 1].ContractKey : null,
            match = match ?? (identifierType is null ? null : new { IdentifierType = identifierType, Identifier = identifier })
        });
    }

    private static async Task<IResult> ReadPageAsync<T, TKey>(NpgsqlDataSource dataSource, string sql, string splitOn, object parameters, int size,
        Func<T, TKey> cursor, CancellationToken token) where T : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var joined = (await connection.QueryAsync<bool, T?, (bool Exists, T? Item)>(
            Command(sql, parameters, null, token), static (exists, item) => (exists, item), splitOn)).AsList();
        if (!joined[0].Exists)
        {
            return Results.NotFound();
        }

        var rows = joined.Select(row => row.Item).OfType<T>().ToList();
        return Results.Ok(new { items = rows.Take(size), next = rows.Count > size ? cursor(rows[size - 1]) : default });
    }

    private static CommandDefinition Command(string sql, object? parameters, NpgsqlTransaction? transaction,
        CancellationToken token) => new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

    private const string FindOrganizationEvidence = """
        SELECT identity.entity_id AS EntityId, identity.source, identity.observation_id AS EvidenceId, organization.organization_kind AS OrganizationKind,
               organization.registry_identifiers AS RegistryIdentifiers,
               organization.invalid_siret AS InvalidSiret, observation.locator,
               document.external_id AS DocumentKey, document.url AS DocumentUrl
        FROM read_model.published_identity AS identity
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = identity.observation_id
        CROSS JOIN LATERAL (
            SELECT locator FROM ingestion.public_observation WHERE id = organization.observation_id LIMIT 1
        ) AS observation
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = identity.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (identity.source, coalesce(linked.document_id, identity.document_id))
        WHERE identity.entity_id = @id AND identity.kind = 'organization'
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = document.id OFFSET 0)
        """;

    private const string LegacyOrganizationId = """
        SELECT CASE WHEN count(*) = 1 THEN (array_agg(identity.id))[1] END
        FROM knowledge.identity AS identity
        WHERE identity.source_entity_id = @key AND identity.kind = 'organization'
        """;

    private const string ContractFields = """

        evidence.contract_key AS ContractKey, evidence.version_key AS VersionKey, evidence.observation_id AS EvidenceId,
        evidence.observation_key AS ObservationKey,
        evidence.market_id AS MarketId, evidence.buyer_siret AS BuyerSiret, evidence.buyer_identifier_valid AS BuyerIdentifierValid,
        evidence.provider, evidence.nature, evidence.subject, evidence.cpv, evidence.procedure,
        evidence.notification_date::text AS NotificationDate, evidence.publication_date::text AS PublicationDate,
        evidence.amount, evidence.duration_months AS DurationMonths,
        coalesce(evidence.notification_date > evidence.publication_date, false) AS DateConflict,
        evidence.locator,
        """;

    private const string DocumentFields = """
        document.source, evidence.publication_scope AS PublicationScope, evidence.revision,
        document.producer, document.title AS Document, document.url AS DocumentUrl,
        document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
        document.provider_updated_at AS DocumentUpdatedAt, document.license
        """;

    private const string NoMatchFields = ", NULL::text AS MatchedRole, NULL::text AS MatchedPartyLocator";
    private const string MatchFields = ", page.role AS MatchedRole, page.locator AS MatchedPartyLocator";
    private const string ContractDocumentFields = DocumentFields + ", document.collected_at AS CollectedAt";

    private const string BrowseContracts = """
        WITH active_batches AS MATERIALIZED (
            SELECT batch.id
            FROM ingestion.source_scope AS accepted
            JOIN knowledge.scope_projection AS published USING (source, scope, revision)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (accepted.source, accepted.scope, accepted.revision)
            WHERE accepted.source = 'decp'
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
        ),
        page AS MATERIALIZED (
            SELECT DISTINCT ON (candidate.contract_key) evidence.*, matched.role, matched.locator AS party_locator
            FROM ingestion.public_contract_observation AS candidate
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_evidence
                WHERE observation_id = candidate.observation_id LIMIT 1
            ) AS evidence
            LEFT JOIN LATERAL (
                SELECT party.role, party.locator
                FROM read_model.public_contract_party AS party
                WHERE party.observation_id = candidate.observation_id AND party.role = @role
                ORDER BY party.party_ordinal LIMIT 1
            ) AS matched ON @role::text IS NOT NULL
            WHERE candidate.batch_id = ANY (ARRAY(SELECT id FROM active_batches)) AND candidate.contract_key > @after
              AND (@role::text IS NULL OR matched.role IS NOT NULL)
            ORDER BY candidate.contract_key, candidate.version_key, candidate.observation_id LIMIT @limit
        )
        SELECT
        """ + ContractFields + ContractDocumentFields + ", evidence.role AS MatchedRole, evidence.party_locator AS MatchedPartyLocator" + """

        FROM page AS evidence JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.contract_key
        """;

    // Keep the identifier and contract cursor on the same party index.
    private const string BrowseParty = """
        WITH page AS MATERIALIZED (
            SELECT DISTINCT ON (candidate.contract_key) candidate.contract_key, candidate.observation_id,
                   candidate.role, candidate.locator
            FROM ingestion.public_contract_party AS candidate
            CROSS JOIN LATERAL (
                SELECT FROM read_model.public_contract_party AS visible
                WHERE visible.observation_id = candidate.observation_id AND visible.party_ordinal = candidate.party_ordinal
                  AND visible.@identifier_column@ = @identifier
                LIMIT 1
            ) AS visible
            WHERE candidate.@identifier_column@ = @identifier
              AND candidate.contract_key > @after
              AND (@contractKey::text IS NULL OR candidate.contract_key = @contractKey)
              AND candidate.identifier_valid AND (@role::text IS NULL OR candidate.role = @role)
            ORDER BY candidate.contract_key, candidate.version_key, candidate.observation_id, candidate.party_ordinal LIMIT @limit
        )
        SELECT
        """ + ContractFields + ContractDocumentFields + MatchFields + """

        FROM page
        JOIN read_model.public_contract_evidence AS evidence ON evidence.observation_id = page.observation_id
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.contract_key
        """;

    private static readonly string BrowseSiren = BrowseParty.Replace("@identifier_column@", "siren", StringComparison.Ordinal);
    private static readonly string BrowseSiret = BrowseParty.Replace("@identifier_column@", "siret", StringComparison.Ordinal);
    private const string LegacyVersions = """
        SELECT version.contract_key AS ContractKey, version.version_key AS VersionKey, active.roles
        FROM (
            SELECT party.contract_key, party.version_key, terms.notification_date,
                   array_agg(party.observation_id) AS ids
            FROM ingestion.public_contract_party AS party
            JOIN ingestion.public_contract_observation AS terms USING (observation_id)
            WHERE party.@identifier_column@ = @identifier
            GROUP BY terms.notification_date, party.contract_key, party.version_key
            ORDER BY terms.notification_date DESC NULLS LAST, party.contract_key, party.version_key
        ) AS version
        CROSS JOIN LATERAL (
            SELECT string_agg(DISTINCT CASE
                       WHEN party.role = 'buyer' THEN 'buyer'
                       WHEN party.modification_key IS NULL THEN 'supplier'
                       ELSE 'modificationSupplier'
                   END, ',') AS roles
            FROM read_model.public_contract_party AS party
            WHERE party.observation_id = ANY (version.ids)
              AND (party.@identifier_column@ = @identifier OR party.identifier_key = @directKey)
            HAVING count(*) > 0
        ) AS active
        ORDER BY version.notification_date DESC NULLS LAST, version.contract_key, version.version_key
        """;

    private const string ContractVersions = """
        WITH page AS MATERIALIZED (
            SELECT DISTINCT ON (version_key) *
            FROM read_model.public_contract_evidence
            WHERE contract_key = @key AND version_key > @after
            ORDER BY version_key, observation_id LIMIT @limit
        ), items AS (
            SELECT
        """ + ContractFields + ContractDocumentFields + NoMatchFields + """

            FROM page AS evidence JOIN ingestion.document AS document ON document.id = evidence.document_id
        )
        SELECT scope.resource_exists, items.*
        FROM (SELECT EXISTS (
            SELECT FROM read_model.public_contract_evidence WHERE contract_key = @key
        ) AS resource_exists) AS scope
        LEFT JOIN items ON scope.resource_exists
        ORDER BY items.VersionKey
        """;

    private const string VersionResource = """
        )
        SELECT scope.resource_exists, items.*
        FROM (SELECT EXISTS (
            SELECT FROM ingestion.public_contract_observation AS candidate
            CROSS JOIN LATERAL (
                SELECT 1 FROM read_model.public_contract_evidence WHERE observation_id = candidate.observation_id LIMIT 1
            ) AS visible
            WHERE candidate.contract_key = @key AND candidate.version_key = @version
        ) AS resource_exists) AS scope
        LEFT JOIN items ON scope.resource_exists
        """;

    private const string VersionEvidence = """
        WITH page AS MATERIALIZED (
            SELECT * FROM read_model.public_contract_evidence
            WHERE contract_key = @key AND version_key = @version AND observation_id > @after
            ORDER BY observation_id LIMIT @limit
        ), items AS (
            SELECT
        """ + ContractFields + ContractDocumentFields + NoMatchFields + """

            FROM page AS evidence JOIN ingestion.document AS document ON document.id = evidence.document_id
        """ + VersionResource + " ORDER BY items.EvidenceId";

    private const string VersionChildrenCandidates = """
        WITH occurrences AS MATERIALIZED (
            SELECT visible.*
            FROM ingestion.public_contract_observation AS candidate
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_evidence WHERE observation_id = candidate.observation_id LIMIT 1
            ) AS visible
            WHERE candidate.contract_key = @key AND candidate.version_key = @version
              AND candidate.observation_id >= @afterEvidence
        ), items AS (
        """;

    private const string PartyFields = """
            evidence.observation_id AS EvidenceId, party.observation_key AS ObservationKey, party.party_ordinal AS Ordinal,
                   party.modification_key AS ModificationKey, party.role, party.identifier_type AS IdentifierType,
                   party.identifier, party.identifier_key AS IdentifierKey, party.identifier_valid AS IdentifierValid,
                   party.siren, party.siret, party.locator,
        """ + DocumentFields;

    private const string VersionParties = VersionChildrenCandidates + "\n SELECT " + PartyFields + """

            FROM occurrences AS evidence
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_party
                WHERE observation_id = evidence.observation_id
                  AND (evidence.observation_id, party_ordinal) > (@afterEvidence, @afterOrdinal)
                ORDER BY party_ordinal LIMIT @limit
            ) AS party
            JOIN ingestion.document AS document ON document.id = evidence.document_id
            ORDER BY evidence.observation_id, party.party_ordinal LIMIT @limit
        """ + VersionResource + " ORDER BY items.EvidenceId, items.Ordinal";

    private const string ModificationFields = """
            evidence.observation_id AS EvidenceId, modification.modification_ordinal AS Ordinal,
                   modification.modification_key AS ModificationKey, modification.number, modification.locator,
                   modification.notification_date::text AS NotificationDate, modification.publication_date::text AS PublicationDate,
                   modification.amount, modification.duration_months AS DurationMonths,
                   coalesce(modification.notification_date > modification.publication_date, false) AS DateConflict,
                   evidence.observation_key || ':modification:' || modification.modification_ordinal AS ObservationKey,
        """ + DocumentFields;

    private const string VersionModifications = VersionChildrenCandidates + "\n SELECT " + ModificationFields + """

            FROM occurrences AS evidence
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_modification
                WHERE observation_id = evidence.observation_id
                  AND (evidence.observation_id, modification_ordinal) > (@afterEvidence, @afterOrdinal)
                ORDER BY modification_ordinal LIMIT @limit
            ) AS modification
            JOIN ingestion.document AS document ON document.id = evidence.document_id
            ORDER BY evidence.observation_id, modification.modification_ordinal LIMIT @limit
        """ + VersionResource + " ORDER BY items.EvidenceId, items.Ordinal";

    private const string LegacyOccurrences = """
        WITH occurrences AS MATERIALIZED (
            SELECT visible.*
            FROM unnest(@contracts, @versions) AS page(contract_key, version_key)
            JOIN ingestion.public_contract_observation AS candidate USING (contract_key, version_key)
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.public_contract_evidence WHERE observation_id = candidate.observation_id LIMIT 1
            ) AS visible
        )
        """;

    private const string LegacyDetails = LegacyOccurrences + "\nSELECT " + ContractFields + ContractDocumentFields + NoMatchFields + """

        FROM occurrences AS evidence
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.observation_id;

        """ + "\n" + LegacyOccurrences + "\nSELECT " + PartyFields + """

        FROM occurrences AS evidence
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.public_contract_party WHERE observation_id = evidence.observation_id OFFSET 0
        ) AS party
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.observation_id, party.party_ordinal;

        """ + "\n" + LegacyOccurrences + "\nSELECT " + ModificationFields + """

        FROM occurrences AS evidence
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.public_contract_modification WHERE observation_id = evidence.observation_id OFFSET 0
        ) AS modification
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.observation_id, modification.modification_ordinal;
        """;

    private sealed record LegacyVersion(string ContractKey, string VersionKey, string Roles);

    private sealed record OrganizationEvidence(Guid EntityId, string Source, long EvidenceId, string OrganizationKind, Array RegistryIdentifiers,
        bool? InvalidSiret, string Locator, string DocumentKey, string DocumentUrl);

    private sealed record ContractRow(string ContractKey, string VersionKey, long EvidenceId, string ObservationKey, string MarketId,
        string BuyerSiret, bool BuyerIdentifierValid, string? Provider, string? Nature, string? Subject, string? Cpv,
        string? Procedure, string? NotificationDate, string? PublicationDate, decimal? Amount, int? DurationMonths,
        bool DateConflict, string Locator, string Source, string PublicationScope, long Revision, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        DateTime? DocumentUpdatedAt, string License, [property: JsonIgnore] DateTime CollectedAt,
        string? MatchedRole, string? MatchedPartyLocator)
    {
        public string? SourceReference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);

        public string? MatchedPartyKey => MatchedPartyLocator is null ? null : $"decp:party:{ObservationKey}:{MatchedPartyLocator}";
        public string? MatchedPartySourceReference => MatchedPartyKey is { } key
            ? CanonicalReads.Reference(ProofKind, Source, Revision, key) : null;

        public object LegacySource(string locator, string? sourceReference, string nature = "procurement-record") => new
        {
            id = sourceReference,
            publicReference = sourceReference is not null,
            sourceReference,
            Producer,
            dataset = "Données essentielles de la commande publique - fichiers consolidés",
            externalId = DocumentVersion.Length > 36 && DocumentVersion[36] == ':' &&
                Guid.TryParseExact(DocumentVersion.AsSpan(0, 36), "D", out var resource) ? resource.ToString("D") : DocumentKey,
            title = Document,
            url = DocumentUrl,
            version = DocumentVersion,
            sha256 = DocumentSha256,
            CollectedAt,
            publishedAt = DocumentUpdatedAt,
            updatedAt = DocumentUpdatedAt,
            License,
            filename = Document.EndsWith(".json", StringComparison.Ordinal) ? Document : null,
            locator,
            nature
        };
    }

    private sealed record PartyRow(long EvidenceId, string ObservationKey, int Ordinal, string? ModificationKey, string Role, string IdentifierType,
        string Identifier, string IdentifierKey, bool IdentifierValid, string? Siren, string? Siret, string Locator, string Source,
        string PublicationScope, long Revision, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License)
    {
        public string? SourceReference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);
    }

    private sealed record ModificationRow(long EvidenceId, int Ordinal, string ModificationKey, int Number, string Locator,
        string? NotificationDate, string? PublicationDate, decimal? Amount, int? DurationMonths, bool DateConflict,
        [property: JsonIgnore] string ObservationKey, string Source, string PublicationScope, long Revision, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        DateTime? DocumentUpdatedAt, string License)
    {
        public string? SourceReference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);
    }
}
