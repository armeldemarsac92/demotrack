using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record RegistryObservation(ObservationEvidence Evidence, string Kind) : Observation(Evidence);

internal sealed class RneImport(NpgsqlDataSource dataSource, EntrepriseConnector enterprises, InpiConnector inpi)
{
    public async Task<SnapshotResult> ImportAsync(string siren, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(siren))
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));

        await using (var db = await dataSource.OpenConnectionAsync(token))
        {
            if (!await db.QuerySingleAsync<bool>(new CommandDefinition("SELECT ingestion.rne_scope_has_evidence(@siren)",
                new { siren }, commandTimeout: 2, cancellationToken: token)))
                throw new InvalidOperationException("Le SIREN doit être attesté par une source publique active indépendante du RNE.");
        }

        // A new restriction must take effect even if INPI access is unavailable.
        var directory = await enterprises.ObserveAsync(siren, token);
        if (directory is { Outcome: EntrepriseObservation.Restricted or EntrepriseObservation.OutsideScope, Document: { } notice })
            return await AcceptAsync(siren, notice, null, null, "annuaire:" + directory.Outcome, token);

        if (!inpi.IsConfigured)
            throw new InvalidOperationException(InpiConnector.AccessPrerequisite);
        var scoped = directory?.Company
            ?? throw new InvalidOperationException("L’Annuaire ne confirme pas une personne morale diffusible.");
        var result = await inpi.ReadAsync(scoped, VerifyHoldersAsync, token);
        if (result.Restriction is { } restriction)
            return await AcceptAsync(siren, restriction.Document, null, restriction.SourceUpdatedAt, "inpi:restricted", token);

        var company = result.Company ?? throw new InvalidOperationException($"Dossier non vérifié ({result.Status}).");
        var updated = company.SourceUpdatedAt ?? throw new InvalidDataException("La date de mise à jour RNE est absente.");
        if (updated > CollectedAt(company.Document))
            throw new InvalidDataException("La mise à jour RNE est postérieure à la collecte.");
        return await AcceptAsync(siren, scoped.Document, company, updated, updated.ToString("O", CultureInfo.InvariantCulture), token);
    }

    private async Task<IReadOnlySet<string>> VerifyHoldersAsync(string[] sirens, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var holders = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT siren FROM unnest(@sirens) AS input(siren) WHERE ingestion.rne_holder_is_eligible(siren)
            """, new { sirens }, commandTimeout: 2, cancellationToken: token));
        return holders.ToHashSet(StringComparer.Ordinal);
    }

    private async Task<SnapshotResult> AcceptAsync(string siren, SourceDocument notice, InpiCompany? company,
        DateTimeOffset? updated, string version, CancellationToken token)
    {
        var restricted = company is null;
        var source = company?.Document ?? notice;
        var collectedAt = CollectedAt(source);
        var checkedAt = DatabaseTime(collectedAt < CollectedAt(notice) ? collectedAt : CollectedAt(notice));
        var providerTime = updated is { } date && date <= collectedAt ? DatabaseTime(date) : (DateTime?)null;
        var key = $"inpi:siren:{siren}";
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, InpiConnector.Source, token);
        SnapshotResult Superseded() => new(null, revision, "superseded", 0);

        if (company is not null && !await db.QuerySingleAsync<bool>(Command("""
            SELECT ingestion.rne_scope_has_evidence(@siren) AND NOT EXISTS (
                SELECT FROM unnest(@holders) AS holder(siren) WHERE NOT ingestion.rne_holder_is_eligible(holder.siren)
            )
            """, new { siren, holders = company.CorporateMandates.Select(m => m.HolderSiren).Distinct().ToArray() })))
            return Superseded();

        var current = await db.QuerySingleOrDefaultAsync<ScopeCheck>(Command("""
            SELECT checked.checked_at AT TIME ZONE 'UTC' AS CheckedAt, checked.restricted,
                   checked.provider_updated_at AT TIME ZONE 'UTC' AS ProviderUpdatedAt,
                   checked.provider_sha256 AS ProviderSha256, document.sha256 AS ProjectionSha256,
                   batch.id AS BatchId, batch.revision
            FROM ingestion.rne_scope_check AS checked
            JOIN ingestion.source_scope AS accepted ON accepted.source = 'inpi' AND accepted.scope = checked.siren
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (accepted.source, accepted.revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE checked.siren = @siren
            """, new { siren }));
        if (current is not null)
        {
            if (checkedAt < current.CheckedAt || (checkedAt == current.CheckedAt && current.Restricted && !restricted))
                return Superseded();

            if (company is not null && current.ProviderUpdatedAt is { } previous)
            {
                if (providerTime < previous)
                    return Superseded();
                if (providerTime == previous && current.ProviderSha256 is { } hash && hash != company.ProviderSha256)
                    throw new InvalidDataException("Deux versions RNE portent la même date officielle avec un contenu différent.");

                // A recheck may recover a withdrawal key missing on an older filtered projection.
                if (providerTime == previous && !current.Restricted)
                    await db.ExecuteAsync(Command("""
                        INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                        SELECT id, 'document', @LegacyDocumentKey FROM ingestion.observation WHERE batch_id = @BatchId
                        ON CONFLICT DO NOTHING
                        """, new { current.BatchId, company.LegacyDocumentKey }));
            }
        }

        if (company is not null && await db.QuerySingleAsync<bool>(Command("""
            SELECT ingestion.rne_document_is_withdrawn(@siren, @key, @Url, @Sha256, @providerTime)
                OR EXISTS (SELECT FROM ingestion.withdrawal WHERE source = 'inpi'
                    AND ((scope = 'document' AND external_id = @LegacyDocumentKey)
                      OR (scope = 'observation' AND external_id = @key)))
            """, new { siren, key, source.Url, source.Sha256, providerTime, company.LegacyDocumentKey })))
        {
            await tx.CommitAsync(token);
            return new(null, revision, "withdrawn", 0);
        }

        SnapshotResult result;
        if (current is not null && current.Restricted == restricted && current.ProjectionSha256 == source.Sha256)
            result = new(current.BatchId, current.Revision, "unchanged", 0);
        else
        {
            var document = new ObservationDocument(key, version, source.Producer, source.Title, source.Url,
                source.License, collectedAt, null, source.Sha256, providerTime);
            var snapshot = Snapshot(document, company);
            var admission = restricted ? PrivateAdmission.Restriction : PrivateAdmission.IndependentFacts;
            result = await SnapshotStore.AcceptAsync(db, tx, snapshot, siren, current?.Revision, token, privateAdmission: admission);
            if (result.Outcome != "accepted")
                return result;

            if (company is not null)
            {
                await db.ExecuteAsync(Command("""
                    INSERT INTO ingestion.registry_unit_observation
                        (observation_id, siren, denomination, legal_form, acronym, creation_date, dissolution_date)
                    SELECT id, @siren, @Denomination, @LegalForm, @Acronym, @created, @dissolved
                    FROM ingestion.observation WHERE batch_id = @BatchId AND kind = 'registry_unit';

                    INSERT INTO ingestion.registry_mandate_observation
                        (observation_id, registered_siren, holder_siren, role_code, effective_date)
                    SELECT observed.id, @siren, item."HolderSiren", item."RoleCode", item."EffectiveDate"
                    FROM json_to_recordset(@mandates::json) AS item("HolderSiren" text, "RoleCode" text, "EffectiveDate" date, "Locator" text)
                    JOIN ingestion.observation AS observed ON observed.batch_id = @BatchId AND observed.locator = item."Locator"
                    """, new
                {
                    result.BatchId,
                    siren,
                    company.Denomination,
                    company.LegalForm,
                    company.Acronym,
                    created = company.CreationDate?.ToDateTime(TimeOnly.MinValue),
                    dissolved = company.DissolutionDate?.ToDateTime(TimeOnly.MinValue),
                    mandates = JsonSerializer.Serialize(company.CorporateMandates)
                }));
            }
        }

        await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.rne_scope_check AS previous (siren, checked_at, restricted, provider_updated_at, provider_sha256)
            VALUES (@siren, @checkedAt, @restricted, @providerTime, @providerHash)
            ON CONFLICT (siren) DO UPDATE SET checked_at = EXCLUDED.checked_at, restricted = EXCLUDED.restricted,
                provider_updated_at = greatest(previous.provider_updated_at, EXCLUDED.provider_updated_at),
                provider_sha256 = CASE
                    WHEN EXCLUDED.provider_updated_at > coalesce(previous.provider_updated_at, '-infinity') THEN EXCLUDED.provider_sha256
                    WHEN EXCLUDED.provider_updated_at = previous.provider_updated_at THEN coalesce(EXCLUDED.provider_sha256, previous.provider_sha256)
                    ELSE previous.provider_sha256 END
            """, new { siren, checkedAt, restricted, providerTime, providerHash = company?.ProviderSha256 }));
        await tx.CommitAsync(token);
        return result;
    }

    private static ObservationSnapshot Snapshot(ObservationDocument document, InpiCompany? company)
    {
        var observations = new List<Observation>();
        var minimum = new Dictionary<string, int>();
        if (company is null)
            return new(InpiConnector.Source, document, [], 1, 0, minimum) { ReviewOnly = true };

        minimum["registry_unit"] = 1;
        var key = document.ExternalId;
        var observedOn = DateOnly.FromDateTime(document.ProviderUpdatedAt!.Value.UtcDateTime);
        void Add(string kind, string id, string locator) => observations.Add(new RegistryObservation(
            new ObservationEvidence(id, locator, "official_record", observedOn, [], IsPublic: false,
                DocumentAliases: [company.LegacyDocumentKey]), kind));
        Add("registry_unit", key, InpiCompany.Locator);
        foreach (var mandate in company.CorporateMandates)
        {
            var effective = mandate.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";
            var mandateKey = $"{key}:mandate:{mandate.HolderSiren}:{mandate.RoleCode}:{effective}";
            Add("registry_mandate", mandateKey, mandate.Locator);
        }

        return new(InpiConnector.Source, document, observations, observations.Count, 0, minimum);
    }

    private static DateTimeOffset CollectedAt(SourceDocument source) =>
        DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime();

    private static DateTime DatabaseTime(DateTimeOffset date) => new(date.UtcTicks - date.UtcTicks % 10, DateTimeKind.Utc);

    private sealed record ScopeCheck(DateTime CheckedAt, bool Restricted, DateTime? ProviderUpdatedAt,
        string? ProviderSha256, string ProjectionSha256, Guid BatchId, long Revision);
}
