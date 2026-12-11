using System.Globalization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record RneEdition(string? ProviderSha256, DateTimeOffset DiffusionCheckedAt, string? LegacyDocumentKey = null)
{
    public bool IsRestricted => ProviderSha256 is null;
}

internal sealed record RneAcceptance(ObservationSnapshot Snapshot, SnapshotResult? Result = null, bool Commit = false);

internal sealed class CanonicalRneObservations(InpiConnector inpi, EntrepriseConnector enterprises,
    NpgsqlDataSource dataSource)
{
    private static readonly IReadOnlyDictionary<string, int> NoCoverage = new Dictionary<string, int>();
    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["registry_unit"] = 1
    };

    public async Task<ObservationSnapshot> ReadAsync(string siren, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(siren))
        {
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));
        }

        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            if (!await IsScopeEligibleAsync(connection, null, siren, [], token))
            {
                throw new InvalidOperationException("Le SIREN doit être attesté par une source publique active indépendante du RNE et autorisé à la diffusion.");
            }
        }

        var directory = await enterprises.ObserveAsync(siren, token);
        if (directory is { Outcome: EntrepriseObservation.Restricted or EntrepriseObservation.OutsideScope, Document: { } notice })
        {
            return NormalizeRestriction(siren, notice, providerUpdatedAt: null, "annuaire:" + directory.Outcome);
        }

        if (!inpi.IsConfigured)
        {
            throw new InvalidOperationException(InpiConnector.AccessPrerequisite);
        }

        var scoped = directory?.Company
            ?? throw new InvalidOperationException("L’Annuaire des Entreprises ne confirme pas une personne morale diffusible pour ce SIREN.");
        var result = await inpi.ReadAsync(scoped, VerifyHoldersAsync, token);
        if (result.Restriction is { } restriction)
        {
            return NormalizeRestriction(siren, restriction.Document, restriction.SourceUpdatedAt, "inpi:restricted");
        }

        if (result.Company is not { } company)
        {
            throw new InvalidOperationException($"Le RNE n’a pas fourni de donnée éligible ({result.Status}).");
        }

        return Normalize(company, CollectedAt(scoped.Document));
    }

    private async Task<IReadOnlySet<string>> VerifyHoldersAsync(string[] sirens, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var holders = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT siren FROM read_model.legal_unit WHERE siren = ANY(@sirens) AND ingestion.rne_scope_is_eligible(siren)
            """, new { sirens }, commandTimeout: 2, cancellationToken: token));
        return holders.ToHashSet(StringComparer.Ordinal);
    }

    // The caller holds the INPI ingestion lock before comparing or updating the scope check.
    internal static async Task<RneAcceptance> PrepareAcceptanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, long revision, CancellationToken token)
    {
        if (snapshot.PublicationScope is not { } siren || !EntrepriseConnector.IsSiren(siren) ||
            snapshot.RegistryEdition is not { } edition || (edition.IsRestricted && snapshot.Observations.Count != 0) ||
            (!edition.IsRestricted && (edition.LegacyDocumentKey is null || snapshot.Document.ProviderUpdatedAt is null)))
        {
            throw new InvalidDataException("Le contrôle de diffusion du lot RNE est absent ou invalide.");
        }

        RneAcceptance Superseded() => new(snapshot, new SnapshotResult(null, revision, "superseded", 0));

        if (!edition.IsRestricted)
        {
            var holders = snapshot.Observations.OfType<RegistryMandateObservation>().Select(mandate => mandate.HolderSiren)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (!await IsScopeEligibleAsync(connection, transaction, siren, holders, token))
                return Superseded();
        }

        var current = await connection.QuerySingleOrDefaultAsync<ScopeCheck>(new CommandDefinition("""
            SELECT checked.checked_at AT TIME ZONE 'UTC' AS CheckedAt, checked.restricted,
                   checked.provider_updated_at AT TIME ZONE 'UTC' AS ProviderUpdatedAt,
                   checked.provider_sha256 AS ProviderSha256, document.sha256 AS ProjectionSha256,
                   batch.id AS BatchId, batch.revision
            FROM ingestion.rne_scope_check AS checked
            JOIN ingestion.source_scope AS accepted ON accepted.source = 'inpi' AND accepted.scope = checked.siren
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (accepted.source, accepted.revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE checked.siren = @siren
            """, new { siren }, transaction, cancellationToken: token));
        var document = snapshot.Document;
        if (current is not null)
        {
            var checkedAt = DatabaseTime(edition.DiffusionCheckedAt);
            if (checkedAt < current.CheckedAt || (checkedAt == current.CheckedAt && current.Restricted && !edition.IsRestricted))
                return Superseded();

            if (!edition.IsRestricted && current.ProviderUpdatedAt is { } previousProviderTime)
            {
                var providerTime = DatabaseTime(document.ProviderUpdatedAt!.Value);
                if (providerTime < previousProviderTime)
                    return Superseded();
                if (providerTime == previousProviderTime && current.ProviderSha256 is { } previousHash &&
                    previousHash != edition.ProviderSha256)
                    throw new InvalidDataException("Deux versions RNE portent la même date officielle avec un contenu différent.");
            }
        }

        if (await DocumentWithdrawnAsync(connection, transaction, snapshot, token))
        {
            // A recheck can recover a legacy key for an edition already accepted before this key was recorded.
            var linkedWithdrawal = current is { Restricted: false } && document.ProviderUpdatedAt is { } updated &&
                current.ProviderUpdatedAt == DatabaseTime(updated) && await AddLegacyKeyAsync(current.BatchId) > 0;
            return new(snapshot, new SnapshotResult(null, revision, "withdrawn", 0), Commit: linkedWithdrawal);
        }

        if (current is not null && current.Restricted == edition.IsRestricted && current.ProjectionSha256 == document.Sha256)
        {
            if (!edition.IsRestricted)
                await AddLegacyKeyAsync(current.BatchId);
            await RecordAcceptanceAsync(connection, transaction, snapshot, token);
            return new(snapshot, new SnapshotResult(current.BatchId, current.Revision, "unchanged", 0), Commit: true);
        }

        // The same provider edition and filtered content can return after an intervening import.
        var version = document.Version + ":capture:" + (revision + 1).ToString(CultureInfo.InvariantCulture);
        return new(snapshot with { Document = document with { Version = version } });

        Task<int> AddLegacyKeyAsync(Guid batchId) => connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
            SELECT observation.id, 'document', @LegacyDocumentKey FROM ingestion.observation AS observation
            WHERE observation.batch_id = @batchId
            ON CONFLICT DO NOTHING
            """, new { batchId, edition.LegacyDocumentKey }, transaction, cancellationToken: token));
    }

    internal static Task RecordAcceptanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, CancellationToken token)
    {
        var edition = snapshot.RegistryEdition!;
        return connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.rne_scope_check AS previous (siren, checked_at, restricted, provider_updated_at, provider_sha256)
            VALUES (@siren, @DiffusionCheckedAt, @IsRestricted, @ProviderUpdatedAt, @ProviderSha256)
            ON CONFLICT (siren) DO UPDATE SET checked_at = EXCLUDED.checked_at, restricted = EXCLUDED.restricted,
                provider_updated_at = greatest(previous.provider_updated_at, EXCLUDED.provider_updated_at),
                provider_sha256 = CASE
                    WHEN EXCLUDED.provider_updated_at > coalesce(previous.provider_updated_at, '-infinity') THEN EXCLUDED.provider_sha256
                    WHEN EXCLUDED.provider_updated_at = previous.provider_updated_at THEN coalesce(EXCLUDED.provider_sha256, previous.provider_sha256)
                    ELSE previous.provider_sha256 END
            """, new { siren = snapshot.PublicationScope, edition.DiffusionCheckedAt, edition.IsRestricted,
                snapshot.Document.ProviderUpdatedAt, edition.ProviderSha256 }, transaction, cancellationToken: token));
    }

    internal static Task<bool> DocumentWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, CancellationToken token)
    {
        var edition = snapshot.RegistryEdition!;
        return edition.IsRestricted ? Task.FromResult(false) : connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT ingestion.rne_document_is_withdrawn(@PublicationScope, @ExternalId, @Url, @Sha256, @ProviderUpdatedAt)
                OR EXISTS (SELECT FROM ingestion.withdrawal WHERE source = 'inpi' AND scope = 'document'
                    AND external_id = @LegacyDocumentKey)
            """, new { snapshot.PublicationScope, snapshot.Document.ExternalId, snapshot.Document.Url, snapshot.Document.Sha256,
                snapshot.Document.ProviderUpdatedAt, edition.LegacyDocumentKey }, transaction, cancellationToken: token));
    }

    private static DateTime DatabaseTime(DateTimeOffset date) => new(date.UtcTicks - date.UtcTicks % 10, DateTimeKind.Utc);

    private sealed record ScopeCheck(DateTime CheckedAt, bool Restricted, DateTime? ProviderUpdatedAt,
        string? ProviderSha256, string ProjectionSha256, Guid BatchId, long Revision);

    private static ObservationSnapshot NormalizeRestriction(string siren, SourceDocument source,
        DateTimeOffset? providerUpdatedAt, string reason)
    {
        var collectedAt = CollectedAt(source);
        var key = $"inpi:siren:{siren}";
        var document = new ObservationDocument(key, reason, source.Producer, source.Title, source.Url,
            source.License, collectedAt, PublishedOn: null, source.Sha256,
            providerUpdatedAt <= collectedAt ? providerUpdatedAt : null);
        return new ObservationSnapshot(InpiConnector.Source, document, [], Received: 0, Rejected: 0,
            NoCoverage, PublicationScope: siren, RegistryEdition: new(null, collectedAt));
    }

    private static Task<bool> IsScopeEligibleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string siren, string[] holders, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT ingestion.rne_scope_is_eligible(@siren) AND NOT EXISTS (
                SELECT FROM unnest(@holders) AS holder(siren)
                WHERE NOT EXISTS (
                    SELECT FROM read_model.legal_unit AS legal WHERE legal.siren = holder.siren
                        AND ingestion.rne_scope_is_eligible(legal.siren)
                )
            )
            """, new { siren, holders }, transaction, commandTimeout: 2, cancellationToken: token));

    private static DateTimeOffset CollectedAt(SourceDocument source) =>
        DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime();

    private static ObservationSnapshot Normalize(InpiCompany company, DateTimeOffset directoryCheckedAt)
    {
        var source = company.Document;
        var collectedAt = CollectedAt(source);
        var updatedAt = company.SourceUpdatedAt
            ?? throw new InvalidDataException("La réponse RNE n’indique pas de date officielle de mise à jour.");
        if (updatedAt > collectedAt)
        {
            throw new InvalidDataException("La date officielle de mise à jour de la réponse RNE est postérieure à sa collecte.");
        }

        var key = $"inpi:siren:{company.Siren}";
        var document = new ObservationDocument(key, updatedAt.ToString("O", CultureInfo.InvariantCulture),
            source.Producer, source.Title, source.Url, source.License, collectedAt, PublishedOn: null, source.Sha256, updatedAt);
        var observedOn = DateOnly.FromDateTime(updatedAt.UtcDateTime);
        ObservationWithdrawalKey[] withdrawalKeys = [new("document", company.LegacyDocumentKey)];
        var observations = new List<Observation>(1 + company.CorporateMandates.Count)
        {
            new RegistryUnitObservation(new ObservationEvidence(key, InpiCompany.Locator, "official_record", observedOn,
                [], IsPublic: false, SourceRecordId: key, WithdrawalKeys: withdrawalKeys),
                company.Siren, company.Denomination, company.LegalForm, company.Acronym, company.CreationDate, company.DissolutionDate)
        };
        foreach (var mandate in company.CorporateMandates)
        {
            var effective = mandate.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";
            var mandateKey = $"{key}:mandate:{mandate.HolderSiren}:{mandate.RoleCode}:{effective}";
            var evidence = new ObservationEvidence(mandateKey, mandate.Locator, "official_record", observedOn,
                [], IsPublic: false, SourceRecordId: mandateKey, WithdrawalKeys: withdrawalKeys);
            observations.Add(new RegistryMandateObservation(evidence, company.Siren, mandate.HolderSiren,
                mandate.RoleCode, mandate.EffectiveDate));
        }

        return new ObservationSnapshot(InpiConnector.Source, document, observations, observations.Count, Rejected: 0,
            MinimumCoverage, PublicationScope: company.Siren,
            RegistryEdition: new(company.ProviderSha256, collectedAt < directoryCheckedAt ? collectedAt : directoryCheckedAt,
                company.LegacyDocumentKey));
    }
}
