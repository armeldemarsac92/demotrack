using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class OrganizationIdentifiers
{
    private sealed record Claim(long ObservationId, string Siren, string Purpose);

    // The composite foreign key already binds the proof to the batch. Using
    // its primary key avoids scanning the new, not yet analyzed batch per row.
    private const string Read = """
        SELECT o.observation_id AS "ObservationId", o.organization_kind AS "OrganizationKind",
               proof.assertion_kind AS "AssertionKind", o.registry_identifiers AS "RegistryIdentifiers",
               o.registry_authority AS "RegistryAuthority", o.invalid_siret AS "InvalidSiret", o.siren_evidence AS "Evidence",
               batch.publication_scope AS "Scope",
               unit.siren AS "RegisterSiren", unit.outcome AS "RegisterOutcome",
               batch.source AS "Source", o.source_entity_id AS "Entity", proof.external_id AS "ExternalId",
               proof.source_record_id AS "SourceRecordId", proof.locator AS "Locator", doc.url AS "Url",
               doc.external_id AS "DocumentKey", doc.version AS "DocumentVersion"
        FROM ingestion.organization_observation o
        JOIN ingestion.observation proof ON proof.id = o.observation_id
        JOIN ingestion.batch batch ON batch.id = o.batch_id
        LEFT JOIN ingestion.legal_unit_observation unit ON unit.batch_id = o.batch_id
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
        JOIN ingestion.document doc ON doc.id = coalesce(linked.document_id, batch.document_id)
        WHERE (cardinality(o.registry_identifiers) > 0 OR o.organization_kind = 'regional_council')
        """;

    internal static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        ObservationSnapshot snapshot, string scope, CancellationToken token)
    {
        if (snapshot.RegisterCheck is { } check)
            await SaveCheckAsync(connection, transaction, batchId, check, scope, snapshot.Observations, token);

        await SaveOriginsAsync(connection, transaction, batchId, snapshot.Observations, token);
        if (!snapshot.Observations.OfType<OrganizationObservation>().Any(o => o.RegistryIdentifiers.Length > 0))
            return;

        var rows = await connection.QueryAsync<RecordedOrganizationIdentifier>(new CommandDefinition(
            Read + " AND o.batch_id = @batchId", new { batchId }, transaction, cancellationToken: token));
        await SaveClaimsAsync(connection, transaction, rows, token);
    }

    private static Task SaveCheckAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid batchId, LegalUnitCheck check,
        string scope, IReadOnlyList<Observation> observations, CancellationToken token)
    {
        if (check.Siren != scope || !BusinessNumbers.IsSiren(scope) ||
            observations is not [OrganizationObservation unit] ||
            (check.Outcome == "checked" && (unit.OrganizationKind != "legal_unit" || !unit.Evidence.IsPublic ||
                unit.SirenEvidence != SirenEvidence.Register || unit.RegistryIdentifiers is not [var id] || id != "siren:" + scope)) ||
            (check.Outcome != "checked" && unit.Evidence.IsPublic) ||
            (check.HeadquartersSiret is { } siret && (!BusinessNumbers.IsSiret(siret) || !siret.StartsWith(scope, StringComparison.Ordinal))))
            throw new InvalidDataException("Le contrôle du registre ne concorde pas avec l’unité légale observée.");

        return db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.legal_unit_observation (batch_id, siren, outcome, legal_form, activity_code,
                                                          administrative_state, created_on, closed_on, headquarters_siret)
            VALUES (@batchId, @Siren, @Outcome, @LegalForm, @ActivityCode, @AdministrativeState,
                    @CreatedOn, @ClosedOn, @HeadquartersSiret)
            """, new
        {
            batchId,
            check.Siren,
            check.Outcome,
            check.LegalForm,
            check.ActivityCode,
            check.AdministrativeState,
            CreatedOn = check.CreatedOn?.ToDateTime(TimeOnly.MinValue),
            ClosedOn = check.ClosedOn?.ToDateTime(TimeOnly.MinValue),
            check.HeadquartersSiret
        }, tx, cancellationToken: token));
    }

    internal static async Task BackfillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        var rows = await connection.QueryAsync<RecordedOrganizationIdentifier>(new CommandDefinition(Read,
            transaction: transaction, commandTimeout: 120, cancellationToken: token));
        var claims = new List<RecordedOrganizationIdentifier>();
        var origins = new List<(long Id, AttestationOrigin Origin)>();
        foreach (var row in rows)
        {
            var recovered = SourceCatalog.RestoreIdentifierOrigin(row);
            if (recovered is not null)
                origins.Add((row.ObservationId, recovered.Origin));
            claims.Add(recovered?.Evidence is { } evidence ? row with { Evidence = evidence.ToString() } : row);
        }
        await SaveClaimsAsync(connection, transaction, claims, token);
        if (origins.Count > 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.organization_identifier_origin(observation_id, original_authority, original_reference, is_original)
                SELECT * FROM unnest(@ids, @authorities, @references, @originals)
                ON CONFLICT (observation_id) DO NOTHING
                """, new
            {
                ids = origins.Select(item => item.Id).ToArray(),
                authorities = origins.Select(item => item.Origin.Authority).ToArray(),
                references = origins.Select(item => item.Origin.Reference).ToArray(),
                originals = origins.Select(item => item.Origin.IsOriginal).ToArray()
            }, transaction, commandTimeout: 120, cancellationToken: token));
        await BiographyIdentifierOrigins.RestoreAsync(connection, transaction, null, token);
    }

    private static async Task SaveOriginsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        IReadOnlyList<Observation> observations, CancellationToken token)
    {
        var origins = observations.OfType<OrganizationObservation>()
            .Where(item => item.IdentifierOrigin is not null)
            .Select(item => (Key: item.Evidence.ExternalId, Origin: item.IdentifierOrigin!)).ToArray();
        if (origins.Length == 0)
            return;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.organization_identifier_origin(observation_id, original_authority, original_reference, is_original)
            SELECT org.observation_id, origin.authority, origin.reference, origin.is_original
            FROM unnest(@keys, @authorities, @references, @originals) origin(key, authority, reference, is_original)
            JOIN ingestion.observation proof ON proof.batch_id = @batchId AND proof.external_id = origin.key
            JOIN ingestion.organization_observation org ON org.observation_id = proof.id
            """, new
        {
            batchId,
            keys = origins.Select(item => item.Key).ToArray(),
            authorities = origins.Select(item => item.Origin.Authority).ToArray(),
            references = origins.Select(item => item.Origin.Reference).ToArray(),
            originals = origins.Select(item => item.Origin.IsOriginal).ToArray()
        }, transaction, cancellationToken: token));
    }

    // A lookup narrows a search to an establishment. It cannot grant an identity or a registration.
    internal static string? LookupNumber(string kind, string?[] identifiers, bool? invalidSiret)
    {
        if (invalidSiret == true)
            return null;

        var siren = identifiers.FirstOrDefault(id => id?.StartsWith("siren:", StringComparison.Ordinal) == true)?[6..];
        if (kind != "legal_unit")
        {
            var sirets = identifiers.OfType<string>().Where(id => id.StartsWith("siret:", StringComparison.Ordinal))
                .Select(id => id[6..]).Distinct(StringComparer.Ordinal).ToArray();
            if (sirets.Length > 0)
                return sirets is [var siret] && BusinessNumbers.IsSiret(siret) &&
                    BusinessNumbers.Consistent(identifiers, siret[..9]) ? siret : null;
        }
        return siren is not null && BusinessNumbers.IsSiren(siren) && BusinessNumbers.Consistent(identifiers, siren)
            ? siren : null;
    }

    private static async Task SaveLookupNumbersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<RecordedOrganizationIdentifier> rows, CancellationToken token)
    {
        var numbers = new List<(long ObservationId, string Siren, string? Siret)>();
        foreach (var row in rows)
            if (LookupNumber(row.OrganizationKind, row.RegistryIdentifiers, row.InvalidSiret) is { } number)
                numbers.Add((row.ObservationId, number[..9], number.Length == 14 ? number : null));

        if (numbers.Count == 0)
            return;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.organization_lookup_number(observation_id, siren, siret)
            SELECT * FROM unnest(@ids::bigint[], @sirens::text[], @sirets::text[])
            ON CONFLICT (observation_id) DO NOTHING
            """, new
        {
            ids = numbers.Select(item => item.ObservationId).ToArray(),
            sirens = numbers.Select(item => item.Siren).ToArray(),
            sirets = numbers.Select(item => item.Siret).ToArray()
        }, transaction, commandTimeout: 120, cancellationToken: token));
    }

    private static async Task SaveClaimsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<RecordedOrganizationIdentifier> rows, CancellationToken token)
    {
        await SaveLookupNumbersAsync(connection, transaction, rows, token);
        var claims = rows.Select(Map).OfType<Claim>().ToArray();
        if (claims.Length == 0)
            return;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.organization_siren_claim(observation_id, siren, purpose)
            SELECT * FROM unnest(@ids::bigint[], @sirens::text[], @purposes::text[])
            ON CONFLICT (observation_id) DO NOTHING
            """, new
        {
            ids = claims.Select(claim => claim.ObservationId).ToArray(),
            sirens = claims.Select(claim => claim.Siren).ToArray(),
            purposes = claims.Select(claim => claim.Purpose).ToArray()
        }, transaction, commandTimeout: 120, cancellationToken: token));
    }

    private static Claim? Map(RecordedOrganizationIdentifier row)
    {
        var siren = row.Siren;
        if (row.InvalidSiret == true || siren is null || !BusinessNumbers.IsSiren(siren))
            return null;

        if (!BusinessNumbers.Consistent(row.RegistryIdentifiers, siren))
            return null;

        var purpose = row.OrganizationKind switch
        {
            "administrative_service" when row.AssertionKind == "official_record" => "registration",
            "registered_interest_organization" when row.AssertionKind == "declaration" && row.RegistryIdentifiers.Length == 1 => "identity",
            "legal_unit" when row.AssertionKind == "official_record" && row.RegistryIdentifiers.Length == 1 => row.Evidence switch
            {
                nameof(SirenEvidence.Attestation) => "identity",
                nameof(SirenEvidence.Register) when row.Scope.Length == 0 => "candidate",
                nameof(SirenEvidence.Register) when row.RegisterOutcome == "checked" && row.RegisterSiren == siren && row.Scope == siren => "register",
                _ => null
            },
            _ => null
        };
        return purpose is null ? null : new Claim(row.ObservationId, siren, purpose);
    }
}
