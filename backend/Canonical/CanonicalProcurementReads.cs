using System.Data;
using System.Globalization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalProcurementReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/contracts", async (string? identifierType, string? identifier, string? role, string? after,
            int? limit, CanonicalProcurementReads reads, CancellationToken token) =>
        {
            if (!ValidPage(after, limit) || !ValidRole(role) || !ValidIdentifier(identifierType, identifier))
            {
                return Results.BadRequest();
            }

            return await reads.BrowseAsync(identifierType, identifier, role, after, limit ?? 25, token);
        });

        routes.MapGet("/entities/{id:guid}/contracts", async (Guid id, string? role, string? after, string? contractKey, int? limit,
            CanonicalProcurementReads reads, CancellationToken token) =>
        {
            if (!ValidPage(after, limit) || !ValidRole(role) || (contractKey is not null && (after is not null || !ValidKey(contractKey))))
            {
                return Results.BadRequest();
            }

            return await reads.BrowseOrganizationAsync(id, role, after, contractKey, limit ?? 25, token);
        });

        routes.MapGet("/contracts/{key}", async (string key, string? after, int? limit,
            CanonicalProcurementReads reads, CancellationToken token) =>
        {
            if (!ValidKey(key) || !ValidPage(after, limit))
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            return await reads.ReadPageAsync<ContractRow, string>(ContractVersions, "ContractKey",
                new { key, after = after ?? "", limit = size + 1 }, size, row => row.VersionKey, token);
        });

        routes.MapGet("/contracts/{key}/versions/{version}/evidence",
            async (string key, string version, long? after, int? limit, CanonicalProcurementReads reads,
                CancellationToken token) =>
        {
            if (!ValidKey(key) || !ValidKey(version) || after is < 1 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            return await reads.ReadPageAsync<ContractRow, long?>(VersionEvidence, "ContractKey",
                new { key, version, after = after ?? 0, limit = size + 1 }, size, row => row.EvidenceId, token);
        });

        routes.MapGet("/contracts/{key}/versions/{version}/parties",
            (string key, string version, string? after, int? limit, CanonicalProcurementReads reads,
                CancellationToken token) => reads.ReadChildrenAsync<PartyRow>(VersionParties, key, version,
                after, limit, row => ChildCursor(row.EvidenceId, row.Ordinal), token));

        routes.MapGet("/contracts/{key}/versions/{version}/modifications",
            (string key, string version, string? after, int? limit, CanonicalProcurementReads reads,
                CancellationToken token) => reads.ReadChildrenAsync<ModificationRow>(VersionModifications, key, version,
                after, limit, row => ChildCursor(row.EvidenceId, row.Ordinal), token));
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

    private async Task<IResult> ReadChildrenAsync<T>(string sql, string key, string version, string? after, int? limit,
        Func<T, string> cursor, CancellationToken token) where T : class
    {
        if (!ValidKey(key) || !ValidKey(version) || limit is < 1 or > 100
            || !TryChildCursor(after, out var afterEvidence, out var afterOrdinal))
        {
            return Results.BadRequest();
        }

        var size = limit ?? 25;
        return await ReadPageAsync(sql, "EvidenceId", new { key, version, afterEvidence, afterOrdinal, limit = size + 1 },
            size, cursor, token);
    }

    private async Task<IResult> BrowseOrganizationAsync(Guid id, string? role, string? after, string? contractKey, int size,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var evidence = await connection.QuerySingleOrDefaultAsync<OrganizationEvidence>(
            Command(FindOrganizationEvidence, new { id }, transaction, token));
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
            IdentifierType = type, Identifier = identifier, EntityId = id, evidence.Source, evidence.EvidenceId,
            evidence.Locator, evidence.DocumentKey, evidence.DocumentUrl
        };
        return await BrowseAsync(connection, transaction, type, identifier, role, after, size, token, match, contractKey);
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

    private async Task<IResult> BrowseAsync(string? identifierType, string? identifier, string? role, string? after,
        int size, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await BrowseAsync(connection, null, identifierType, identifier, role, after, size, token);
    }

    private static async Task<IResult> BrowseAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string? identifierType, string? identifier, string? role, string? after, int size, CancellationToken token,
        object? match = null, string? contractKey = null)
    {
        var sql = identifierType switch
        {
            "SIREN" => BrowseSiren,
            "SIRET" => BrowseSiret,
            _ => BrowseContracts
        };
        var rows = (await connection.QueryAsync<ContractRow>(Command(sql,
            new { identifier, role, after = after ?? "", contractKey, limit = size + 1 }, transaction, token))).AsList();
        return Results.Ok(new
        {
            items = rows.Take(size), next = rows.Count > size ? rows[size - 1].ContractKey : null,
            match = match ?? (identifierType is null ? null : new { IdentifierType = identifierType, Identifier = identifier })
        });
    }

    private async Task<IResult> ReadPageAsync<T, TKey>(string sql, string splitOn, object parameters, int size,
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

    private static CommandDefinition Command(string sql, object parameters, NpgsqlTransaction? transaction,
        CancellationToken token) => new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

    private const string FindOrganizationEvidence = """
        WITH requested AS MATERIALIZED (
            SELECT * FROM read_model.projected_identity WHERE entity_id = @id AND kind = 'organization'
        )
        SELECT identity.source, identity.observation_id AS EvidenceId, organization.organization_kind AS OrganizationKind,
               organization.registry_identifiers AS RegistryIdentifiers,
               organization.invalid_siret AS InvalidSiret, observation.locator,
               document.external_id AS DocumentKey, document.url AS DocumentUrl
        FROM requested AS identity
        CROSS JOIN LATERAL (
            SELECT 1 FROM read_model.identity WHERE entity_id = identity.entity_id LIMIT 1
        ) AS visible
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = identity.observation_id
        CROSS JOIN LATERAL (
            SELECT locator FROM ingestion.public_observation WHERE id = organization.observation_id LIMIT 1
        ) AS observation
        JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
        JOIN ingestion.document AS document ON document.id = identity.document_id
        WHERE CASE
            WHEN batch.publication_scope = '' THEN EXISTS (
                SELECT FROM ingestion.source AS source
                JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (source.key, source.revision)
                WHERE source.key = identity.source AND identity.revision <= projection.revision
            )
            ELSE EXISTS (
                SELECT FROM ingestion.source_scope AS accepted
                JOIN knowledge.scope_projection AS published USING (source, scope, revision)
                WHERE (accepted.source, accepted.scope, accepted.revision) = (batch.source, batch.publication_scope, batch.revision)
            )
        END
        """;

    private const string ContractFields = """

        evidence.contract_key AS ContractKey, evidence.version_key AS VersionKey, evidence.observation_id AS EvidenceId,
        evidence.observation_key AS ObservationKey,
        evidence.market_id AS MarketId, evidence.buyer_siret AS BuyerSiret, evidence.buyer_identifier_valid AS BuyerIdentifierValid,
        evidence.provider, evidence.nature, evidence.subject, evidence.cpv, evidence.procedure,
        evidence.notification_date AS NotificationDate, evidence.publication_date AS PublicationDate,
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
    private const string MatchFields = ", matched.role AS MatchedRole, matched.locator AS MatchedPartyLocator";

    private const string BrowseContracts = """
        WITH active_batches AS (
            SELECT batch.id
            FROM ingestion.source_scope AS accepted
            JOIN knowledge.scope_projection AS published USING (source, scope, revision)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (accepted.source, accepted.scope, accepted.revision)
            WHERE accepted.source = 'decp'
        ),
        page AS MATERIALIZED (
            SELECT DISTINCT ON (item.contract_key) item.*
            FROM active_batches AS batch
            CROSS JOIN LATERAL (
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
                WHERE candidate.batch_id = batch.id AND candidate.contract_key > @after
                  AND (@role::text IS NULL OR matched.role IS NOT NULL)
                ORDER BY candidate.contract_key, candidate.version_key, candidate.observation_id LIMIT @limit
            ) AS item
            ORDER BY item.contract_key, item.version_key, item.observation_id LIMIT @limit
        )
        SELECT
        """ + ContractFields + DocumentFields + ", evidence.role AS MatchedRole, evidence.party_locator AS MatchedPartyLocator" + """

        FROM page AS evidence JOIN ingestion.document AS document ON document.id = evidence.document_id
        ORDER BY evidence.contract_key
        """;

    // Keep the identifier and contract cursor on the same party index.
    private const string BrowseParty = """
        WITH page AS MATERIALIZED (
            SELECT DISTINCT ON (candidate.contract_key) candidate.contract_key, candidate.observation_id
            FROM ingestion.public_contract_party AS candidate
            CROSS JOIN LATERAL (
                SELECT FROM read_model.public_contract_party AS visible
                WHERE visible.observation_id = candidate.observation_id AND visible.party_ordinal = candidate.party_ordinal
                LIMIT 1
            ) AS visible
            WHERE candidate.@identifier_column@ = @identifier AND candidate.contract_key > @after
              AND (@contractKey::text IS NULL OR candidate.contract_key = @contractKey)
              AND candidate.identifier_valid AND (@role::text IS NULL OR candidate.role = @role)
            ORDER BY candidate.contract_key, candidate.version_key, candidate.observation_id LIMIT @limit
        )
        SELECT
        """ + ContractFields + DocumentFields + MatchFields + """

        FROM page
        JOIN read_model.public_contract_evidence AS evidence ON evidence.observation_id = page.observation_id
        JOIN ingestion.document AS document ON document.id = evidence.document_id
        CROSS JOIN LATERAL (
            SELECT party.role, party.locator
            FROM read_model.public_contract_party AS party
            WHERE party.observation_id = page.observation_id AND party.@identifier_column@ = @identifier
              AND party.identifier_valid AND (@role::text IS NULL OR party.role = @role)
            ORDER BY party.party_ordinal LIMIT 1
        ) AS matched
        ORDER BY evidence.contract_key
        """;

    private static readonly string BrowseSiren = BrowseParty.Replace("@identifier_column@", "siren", StringComparison.Ordinal);
    private static readonly string BrowseSiret = BrowseParty.Replace("@identifier_column@", "siret", StringComparison.Ordinal);

    private const string ContractVersions = """
        WITH page AS MATERIALIZED (
            SELECT DISTINCT ON (version_key) *
            FROM read_model.public_contract_evidence
            WHERE contract_key = @key AND version_key > @after
            ORDER BY version_key, observation_id LIMIT @limit
        ), items AS (
            SELECT
        """ + ContractFields + DocumentFields + NoMatchFields + """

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
        """ + ContractFields + DocumentFields + NoMatchFields + """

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

    private const string VersionParties = VersionChildrenCandidates + """
            SELECT evidence.observation_id AS EvidenceId, party.observation_key AS ObservationKey, party.party_ordinal AS Ordinal,
                   party.modification_key AS ModificationKey, party.role, party.identifier_type AS IdentifierType,
                   party.identifier, party.identifier_key AS IdentifierKey, party.identifier_valid AS IdentifierValid,
                   party.siren, party.siret, party.locator,
        """ + DocumentFields + """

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

    private const string VersionModifications = VersionChildrenCandidates + """
            SELECT evidence.observation_id AS EvidenceId, modification.modification_ordinal AS Ordinal,
                   modification.modification_key AS ModificationKey, modification.number, modification.locator,
                   modification.notification_date AS NotificationDate, modification.publication_date AS PublicationDate,
                   modification.amount, modification.duration_months AS DurationMonths,
                   coalesce(modification.notification_date > modification.publication_date, false) AS DateConflict,
        """ + DocumentFields + """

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

    private sealed record OrganizationEvidence(string Source, long EvidenceId, string OrganizationKind, Array RegistryIdentifiers,
        bool? InvalidSiret, string Locator, string DocumentKey, string DocumentUrl);

    private sealed record ContractRow(string ContractKey, string VersionKey, long EvidenceId, string ObservationKey, string MarketId,
        string BuyerSiret, bool BuyerIdentifierValid, string? Provider, string? Nature, string? Subject, string? Cpv,
        string? Procedure, DateOnly? NotificationDate, DateOnly? PublicationDate, decimal? Amount, int? DurationMonths,
        bool DateConflict, string Locator, string Source, string PublicationScope, long Revision, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        DateTime? DocumentUpdatedAt, string License, string? MatchedRole, string? MatchedPartyLocator);

    private sealed record PartyRow(long EvidenceId, string ObservationKey, int Ordinal, string? ModificationKey, string Role, string IdentifierType,
        string Identifier, string IdentifierKey, bool IdentifierValid, string? Siren, string? Siret, string Locator, string Source,
        string PublicationScope, long Revision, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License);

    private sealed record ModificationRow(long EvidenceId, int Ordinal, string ModificationKey, int Number, string Locator,
        DateOnly? NotificationDate, DateOnly? PublicationDate, decimal? Amount, int? DurationMonths, bool DateConflict,
        string Source, string PublicationScope, long Revision, string Producer, string Document, string DocumentUrl,
        string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License);
}
