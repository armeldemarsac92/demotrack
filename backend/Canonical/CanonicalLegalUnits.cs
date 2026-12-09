using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record LegalUnitCollection(string Outcome, ObservationSnapshot? Snapshot, LegalUnitDetails? Details);

internal sealed record LegalUnitDetails(string Siren, string Outcome, string? LegalForm, string? ActivityCode,
    string? AdministrativeState, DateOnly? CreatedOn, DateOnly? ClosedOn, string? HeadquartersSiret);

internal sealed class CanonicalLegalUnits(EntrepriseConnector connector, NpgsqlDataSource dataSource)
{
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public async Task<LegalUnitCollection> CollectAsync(string siren, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(siren))
        {
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));
        }

        if (!await IsAttestedAsync(siren, token))
        {
            return new LegalUnitCollection("unattested", null, null);
        }

        var result = await connector.ObserveAsync(siren, token);
        if (result?.Document is not { } proof)
        {
            return new LegalUnitCollection(result?.Outcome ?? "inconclusive", null, null);
        }

        var entityKey = $"entreprises:siren:{siren}";
        var observedAt = DateTimeOffset.Parse(proof.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime();
        var company = result.Company;
        var acronym = company?.Sigle is { } sigle && Regex.IsMatch(sigle, @"\A[A-Z][A-Z0-9]{1,11}\z")
            ? sigle : null;
        var version = observedAt.ToString("O", CultureInfo.InvariantCulture);
        // Keep the source fingerprint and distinguish the mapping even if both captures have the same timestamp.
        if (acronym is not null)
            version += ":acronym";
        var document = new ObservationDocument($"annuaire:siren:{siren}", version,
            proof.Producer, proof.Title, proof.Url, proof.License, observedAt, PublishedOn: null, proof.Sha256);
        Observation[] observations = company is null ? [] :
        [
            new OrganizationObservation(new ObservationEvidence(entityKey, EntrepriseRecord.Locator, "official_record",
                DateOnly.FromDateTime(observedAt.UtcDateTime), [], SourceRecordId: entityKey),
                entityKey, company.Denomination, "legal_unit", "unknown", null, [], [$"siren:{siren}"], Acronym: acronym)
        ];
        var snapshot = new ObservationSnapshot(EntrepriseConnector.Source, document, observations, Received: 1,
            Rejected: 0, NoMinimumCoverage, PublicationScope: siren);
        var details = new LegalUnitDetails(siren, result.Outcome, company?.NatureJuridique, company?.ActivitePrincipale,
            company?.EtatAdministratif, company?.DateCreation, company?.DateFermeture, company?.SiretSiege);
        return new LegalUnitCollection(result.Outcome, snapshot, details);
    }

    private async Task<bool> IsAttestedAsync(string siren, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition(
            "SELECT ingestion.legal_unit_has_attestation(@siren)", new { siren },
            commandTimeout: 2, cancellationToken: token));
    }

    // A trusted restriction still takes effect if its original attestation disappeared during the request.
    private const string AcceptanceSupport = """
        batch.id = @batchId AND batch.source = 'entreprises' AND batch.publication_scope = @Siren
        AND (@Outcome <> 'checked' OR ingestion.legal_unit_has_attestation(@Siren))
        """;

    internal static async Task<bool> HasAcceptanceSupportAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid batchId, LegalUnitDetails details, CancellationToken token) =>
        EntrepriseConnector.IsSiren(details.Siren) && await connection.QuerySingleAsync<bool>(new CommandDefinition(
            $"SELECT EXISTS (SELECT FROM ingestion.batch AS batch WHERE {AcceptanceSupport})",
            new { batchId, details.Siren, details.Outcome }, transaction, cancellationToken: token));

    public static async Task PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        LegalUnitDetails details, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(details.Siren))
        {
            throw new InvalidDataException("Le SIREN de l’unité légale est invalide.");
        }

        var inserted = await connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO ingestion.legal_unit_observation (batch_id, siren, outcome, legal_form, activity_code,
                                                         administrative_state, created_on, closed_on, headquarters_siret)
            SELECT batch.id, @Siren, @Outcome, @LegalForm, @ActivityCode,
                   @AdministrativeState, @CreatedOn, @ClosedOn, @HeadquartersSiret
            FROM ingestion.batch AS batch
            WHERE {AcceptanceSupport}
            """, new { batchId, details.Siren, details.Outcome, details.LegalForm, details.ActivityCode,
                details.AdministrativeState, details.CreatedOn, details.ClosedOn, details.HeadquartersSiret },
            transaction, cancellationToken: token));
        if (inserted != 1)
        {
            throw new InvalidDataException("Le SIREN doit être attesté par une source publique active.");
        }
    }

    public static void MapCanonicalReads(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/legal-units/{siren}", async (string siren, CanonicalLegalUnits reads, CancellationToken token) =>
        {
            if (!EntrepriseConnector.IsSiren(siren))
            {
                return Results.BadRequest();
            }

            var unit = await reads.FindAsync(siren, token);
            return unit is null ? Results.NotFound() : Results.Ok(unit.ToEntry());
        });
        routes.MapGet("/entities/{id:guid}/legal-unit", async (Guid id, CanonicalLegalUnits reads, CancellationToken token) =>
        {
            var result = await reads.FindForOrganizationAsync(id, token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });
    }

    private const string LegalUnitColumns = """
        SELECT unit.entity_id AS EntityId, unit.siren, unit.display_name AS Name,
               unit.legal_form AS LegalForm, unit.activity_code AS ActivityCode,
               unit.administrative_state AS AdministrativeState, unit.created_on AS CreatedOn, unit.closed_on AS ClosedOn,
               unit.headquarters_siret AS HeadquartersSiret, unit.observation_id AS EvidenceId,
               unit.source, unit.revision, unit.external_id AS ObservationKey, unit.locator,
               unit.producer, unit.document_key AS DocumentKey, unit.document_version AS DocumentVersion,
               unit.document_url AS DocumentUrl, unit.document_sha256 AS DocumentSha256, unit.collected_at AS CollectedAt
        """;

    private async Task<LegalUnitRow?> FindAsync(string siren, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<LegalUnitRow>(new CommandDefinition(LegalUnitColumns + """

            FROM read_model.legal_unit AS unit
            WHERE unit.siren = @siren
            """, new { siren }, commandTimeout: 2, cancellationToken: token));
    }

    private async Task<OrganizationLegalUnit?> FindForOrganizationAsync(Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var entries = await connection.QueryAsync<LegalUnitRow, OrganizationIdentifierProof, OrganizationLegalUnit>(
            new CommandDefinition(LegalUnitColumns + """

                 , entry.entity_id AS OrganizationId, detail.organization_kind AS OrganizationKind,
                   detail.registry_identifiers AS RegistryIdentifiers, proof.id AS EvidenceId, entry.source,
                   entry.revision, proof.external_id AS ObservationKey, proof.locator, document.producer,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion, document.url AS DocumentUrl,
                   document.sha256 AS DocumentSha256, document.collected_at AS CollectedAt,
                   proof.document_references AS OtherReferences, detail.usage_name AS UsageName
            FROM read_model.identity AS entry
            CROSS JOIN LATERAL (
                SELECT id, external_id, locator, document_references
                FROM ingestion.public_observation
                WHERE id = entry.observation_id
                LIMIT 1
            ) AS proof
            JOIN ingestion.organization_observation AS detail ON detail.observation_id = proof.id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
            JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, entry.document_id)
            JOIN LATERAL (
                SELECT link.siren
                FROM read_model.lobbying_legal_unit_identity_evidence AS link
                WHERE entry.source = 'lobbying' AND (link.alias_id, link.alias_observation_id) = (entry.entity_id, proof.id)
                  AND link.siren = split_part(entry.source_entity_id, ':', 4)
                UNION ALL
                SELECT registration.siren
                FROM read_model.organization_registration AS registration
                WHERE entry.source = 'dila' AND (registration.organization_id, registration.organization_observation_id)
                    = (entry.entity_id, proof.id)
                UNION ALL
                SELECT right(entry.source_entity_id, 9) WHERE entry.source = 'entreprises'
            ) AS registry ON true
            JOIN read_model.verified_legal_unit_registration AS unit ON unit.siren = registry.siren
            WHERE entry.entity_id = @id AND entry.kind = 'organization'
              AND (entry.source <> 'entreprises' OR entry.observation_id = unit.observation_id)
            LIMIT 2
            """, new { id }, commandTimeout: 2, cancellationToken: token),
            (unit, proof) => new OrganizationLegalUnit(unit.ToEntry(), proof), splitOn: "OrganizationId");
        var matches = entries.AsList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private sealed record LegalUnitRow(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, DateOnly? CreatedOn, DateOnly? ClosedOn, string? HeadquartersSiret,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt)
    {
        public LegalUnitEntry ToEntry() => new(EntityId, Siren, Name, LegalForm, ActivityCode, AdministrativeState,
            CreatedOn, ClosedOn, HeadquartersSiret, new RegistrationProof(EvidenceId, Source, Revision, ObservationKey,
                Locator, Producer, DocumentKey, DocumentVersion, DocumentUrl, DocumentSha256, CollectedAt));
    }

    private sealed record LegalUnitEntry(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, DateOnly? CreatedOn, DateOnly? ClosedOn, string? HeadquartersSiret,
        RegistrationProof Proof);

    private sealed record RegistrationProof(long EvidenceId, string Source, long Revision, string ObservationKey,
        string Locator, string Producer, string DocumentKey, string DocumentVersion, string DocumentUrl, string DocumentSha256,
        DateTime CollectedAt);

    private sealed record OrganizationLegalUnit(LegalUnitEntry LegalUnit, OrganizationIdentifierProof IdentifierProof);

    private sealed record OrganizationIdentifierProof(Guid OrganizationId, string OrganizationKind, Array RegistryIdentifiers,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt, Array OtherReferences,
        string? UsageName);
}
