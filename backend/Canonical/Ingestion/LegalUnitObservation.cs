using System.Globalization;
using System.Text.RegularExpressions;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class LegalUnitObservation
{
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    internal static Task<SnapshotResult> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EntrepriseObservation result, CancellationToken token)
    {
        var proof = result.Document ?? throw new InvalidDataException("Le contrôle de l’unité légale doit être documenté.");
        var observedAt = DateTimeOffset.Parse(proof.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime();
        var document = new ObservationDocument($"annuaire:siren:{result.Siren}",
            observedAt.ToString("O", CultureInfo.InvariantCulture), proof.Producer, proof.Title, proof.Url, proof.License,
            observedAt, PublishedOn: null, proof.Sha256, ProviderUpdatedAt: observedAt);

        var company = result.Outcome == EntrepriseObservation.Found ? result.Company : null;
        var acronym = company?.Sigle is { } sigle && Regex.IsMatch(sigle, @"\A[A-Z][A-Z0-9]{1,11}\z")
            ? sigle : null;
        var key = $"entreprises:siren:{result.Siren}";
        var evidence = new ObservationEvidence(key, EntrepriseRecord.Locator, "official_record",
            DateOnly.FromDateTime(observedAt.UtcDateTime), [], IsPublic: company is not null, SourceRecordId: key);
        var observation = company is null
            ? new OrganizationObservation(evidence, key, proof.Title, "unknown", "unknown", null, [], [])
            : new OrganizationObservation(evidence, key, company.Denomination, "legal_unit", "unknown", null, [],
                [$"siren:{result.Siren}"], SirenEvidence: SirenEvidence.Register, Acronym: acronym)
            { IdentifierOrigin = RegisterOrigin(result.Siren) };
        var snapshot = new ObservationSnapshot(EntrepriseConnector.Source, document, [observation], Received: 1,
            Rejected: 0, NoMinimumCoverage)
        {
            RegisterCheck = new(result.Siren, result.Outcome, company?.NatureJuridique, company?.ActivitePrincipale,
                company?.EtatAdministratif, company?.DateCreation, company?.DateFermeture, company?.SiretSiege)
        };

        return SnapshotStore.AcceptAsync(connection, transaction, snapshot,
            scope: result.Siren, correctedRevision: null, token);
    }

    private static AttestationOrigin RegisterOrigin(string siren) => new("insee:sirene", siren, IsOriginal: true);

    internal static RecoveredOrganizationIdentifier? RestoreIdentifierOrigin(RecordedOrganizationIdentifier record)
    {
        if (record is not
            {
                OrganizationKind: "legal_unit", AssertionKind: "official_record", RegisterOutcome: "checked",
                RegisterSiren: { } siren, Evidence: null or nameof(SirenEvidence.Register)
            } || record.Scope != siren || record.Siren != siren ||
            !BusinessNumbers.IsSiren(siren) || record.Entity != "entreprises:siren:" + siren ||
            record.ExternalId != record.Entity || record.SourceRecordId != record.ExternalId ||
            record.Locator != EntrepriseRecord.Locator || record.Url != "https://recherche-entreprises.api.gouv.fr/search?q=" + siren)
            return null;
        return new(RegisterOrigin(siren), record.Evidence is null ? SirenEvidence.Register : null);
    }
}
