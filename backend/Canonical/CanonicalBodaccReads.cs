using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static void MapBodaccReads(RouteGroupBuilder routes)
    {
        routes.MapGet("/entities/{id:guid}/bodacc-mandates", async (Guid id, long? after, int? limit,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var size = limit ?? 25;
            await using var connection = await reads.dataSource.OpenConnectionAsync(token);
            var items = await ReadBodaccMandatesAsync(connection, null, BodaccForPerson,
                new { id, after = after ?? 0, limit = size + 1 }, token);
            return Results.Ok(new { items = items.Take(size), next = items.Count > size ? items[size - 1].PositionEvidenceId : (long?)null });
        });

        routes.MapGet("/positions/{evidenceId:long}/bodacc-mandate", async (long evidenceId,
            CanonicalReads reads, CancellationToken token) =>
        {
            if (evidenceId < 1)
                return Results.BadRequest();

            await using var connection = await reads.dataSource.OpenConnectionAsync(token);
            var items = await ReadBodaccMandatesAsync(connection, null, BodaccForPositions,
                new { ids = new[] { evidenceId }, limit = 1 }, token);
            return items.SingleOrDefault() is { } item ? Results.Ok(item) : Results.NotFound();
        });
    }

    private static async Task AttachBodaccMandatesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<PositionDetail> positions, CancellationToken token)
    {
        var ids = positions.Where(row => row is { Source: "hatvp", PositionKind: "management", DeclaredRetained: not false })
            .Select(row => row.EvidenceId).ToArray();
        if (ids.Length == 0)
            return;

        var mandates = (await ReadBodaccMandatesAsync(connection, transaction, BodaccForPositions,
            new { ids, limit = ids.Length }, token)).ToDictionary(row => row.PositionEvidenceId);
        for (var index = 0; index < positions.Count; index++)
        {
            var position = positions[index];
            if (mandates.TryGetValue(position.EvidenceId, out var mandate))
                positions[index] = position with
                {
                    ConfirmedMandate = mandate,
                    Sector = position.Sector is null or "unknown" ? mandate.Sector ?? position.Sector : position.Sector
                };
        }
    }

    private static async Task<List<BodaccMandate>> ReadBodaccMandatesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string candidates, object parameters, CancellationToken token)
    {
        var rows = await connection.QueryAsync<BodaccMandate, BodaccNotice, RegistrationProof?, (BodaccMandate Mandate, BodaccNotice Notice, RegistrationProof? Proof)>(
            new CommandDefinition(candidates + "\n" + BodaccMandateMatches + "\n" + BodaccMandateProofs, parameters,
                transaction, commandTimeout: 2, cancellationToken: token),
            static (mandate, notice, proof) => (mandate, notice, proof), splitOn: "EvidenceId,EvidenceId");
        return rows.GroupBy(row => row.Mandate.PositionEvidenceId).Select(group =>
        {
            var first = group.First();
            return first.Mandate with { Notices = group.Select(row => row.Notice).ToArray(), LegalUnitProof = first.Proof };
        }).ToList();
    }

    private const string BodaccForPerson = """
        WITH candidates AS MATERIALIZED (
            SELECT DISTINCT role.observation_id, role.external_id, role.person_id
            FROM read_model.resolve_public_graph_node(@id) AS root
            CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, @after) AS links
            CROSS JOIN unnest(links.members) AS member(id)
            JOIN read_model.projected_position AS role ON role.person_id = member.id
            WHERE root.kind = 'person' AND role.source = 'hatvp' AND role.observation_id > @after
        )
        """;

    private const string BodaccForPositions = """
        WITH candidates AS MATERIALIZED (
            SELECT observation_id, external_id, person_id FROM read_model.projected_position
            WHERE observation_id = ANY(@ids) AND source = 'hatvp'
        )
        """;

    private const string BodaccMandateMatches = """
        , matches AS MATERIALIZED (
            SELECT mandate.*
            FROM candidates AS candidate
            JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('bodacc', candidate.external_id)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (scope.source, scope.scope, scope.revision)
            CROSS JOIN LATERAL (
                SELECT mandate.* FROM read_model.bodacc_mandate AS mandate
                WHERE (mandate.batch_id, mandate.position_observation_id, mandate.person_id) =
                      (batch.id, candidate.observation_id, candidate.person_id)
                LIMIT 1
            ) AS mandate
            ORDER BY mandate.position_observation_id LIMIT @limit
        )
        """;

    internal const string BodaccNoticeColumns = $$"""
        document.version AS EvidenceId, document.id AS DocumentId, document.external_id AS DocumentKey,
        document.url AS DocumentUrl, document.sha256 AS DocumentSha256, document.producer,
        document.title AS Document, document.license, document.published_on::text AS PublishedOn,
        document.collected_at AS CollectedAt, proof.record_url AS RecordUrl, proof.locator, proof.nature,
        proof.verified_facts::jsonb ->> 'transition' AS Transition,
        {{BodaccMandates.EffectiveDateSql}} AS EffectiveOn
        """;

    private const string BodaccMandateProofs = $$"""
        SELECT mandate.position_observation_id AS PositionEvidenceId, mandate.position_key AS PositionKey,
               mandate.position_locator AS PositionLocator, mandate.declaration_observation_id AS DeclarationEvidenceId,
               mandate.declaration_locator AS DeclarationLocator, mandate.person_id AS PersonId,
               mandate.organization_id AS OrganizationId, mandate.siren, mandate.revision, mandate.collected_at AS CollectedAt,
               role.title, organization.display_name AS OrganizationName, role.declared_retained AS DeclaredRetained,
               CASE WHEN ingestion.bodacc_private_sector(mandate.batch_id) THEN 'private' END AS Sector,
               unit.entity_id AS LegalUnitId, unit.display_name AS LegalUnitName,
               {{BodaccNoticeColumns}},
               unit.observation_id AS EvidenceId, unit.source, unit.revision, unit.external_id AS ObservationKey,
               unit.locator, unit.producer, unit.document_key AS DocumentKey, unit.document_version AS DocumentVersion,
               unit.document_url AS DocumentUrl, unit.document_sha256 AS DocumentSha256, unit.collected_at AS CollectedAt,
               unit.title AS Document, unit.license
        FROM matches AS mandate
        JOIN ingestion.position_observation AS role ON role.observation_id = mandate.position_observation_id
        JOIN read_model.projected_identity AS organization ON organization.entity_id = mandate.organization_id
        LEFT JOIN LATERAL (
            SELECT registration.*, document.title, document.license
            FROM knowledge.corporate_mandate_organization AS binding
            JOIN read_model.verified_legal_unit_registration AS registration
              ON (registration.entity_id, registration.observation_id, registration.siren) =
                 (binding.legal_unit_id, binding.legal_unit_observation_id, binding.siren)
            JOIN ingestion.batch AS edition ON (edition.source, edition.revision) = (registration.source, registration.revision)
            JOIN ingestion.document AS document ON document.id = edition.document_id
            WHERE (binding.position_observation_id, binding.position_key, binding.mandate_batch_id, binding.siren) =
                  (mandate.position_observation_id, mandate.position_key, mandate.batch_id, mandate.siren)
            LIMIT 1
        ) AS unit ON true
        JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = mandate.batch_id
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY mandate.position_observation_id, proof.ordinal
        """;

    private const string CorporateBoundPositions = """
        SELECT position_observation_id AS observation_id FROM read_model.corporate_mandate_organization
        WHERE legal_unit_id = ANY(@members)
        """;

    private sealed record BodaccMandate(long PositionEvidenceId, string PositionKey, string PositionLocator,
        long DeclarationEvidenceId, string DeclarationLocator, Guid PersonId, Guid OrganizationId, string Siren,
        long Revision, DateTime CollectedAt, string Title, string OrganizationName, bool? DeclaredRetained, string? Sector,
        [property: JsonIgnore] Guid? LegalUnitId, [property: JsonIgnore] string? LegalUnitName)
    {
        public string Source => "bodacc";
        public BodaccNotice[] Notices { get; init; } = [];
        [JsonIgnore]
        public RegistrationProof? LegalUnitProof { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CorporateMandateOrganization? CorporateMandateOrganization =>
            LegalUnitId is { } id && LegalUnitName is { } name && LegalUnitProof?.SourceReference is { } reference
                ? new(id, name, Siren, reference) : null;
    }

    internal sealed record BodaccNotice(string EvidenceId, long DocumentId, string DocumentKey, string DocumentUrl,
        string DocumentSha256, string Producer, string Document, string License, string? PublishedOn, DateTime CollectedAt,
        string RecordUrl, string Locator, string Nature, string? Transition, string? EffectiveOn);

    private sealed record CorporateMandateOrganization(Guid LegalUnitId, string Name, string Siren, string SourceReference);
    private sealed record CorporateMandate(string Siren, BodaccNotice[] Notices);
}
