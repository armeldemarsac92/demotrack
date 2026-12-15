using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class LegalUnitObservation
{
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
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
                [$"siren:{result.Siren}"], SirenEvidence: SirenEvidence.Register, Acronym: acronym);
        var snapshot = new ObservationSnapshot(EntrepriseConnector.Source, document, [observation], Received: 1,
            Rejected: 0, NoMinimumCoverage);

        var accepted = await SnapshotStore.AcceptAsync(connection, transaction, snapshot,
            scope: result.Siren, correctedRevision: null, token);
        if (accepted.Outcome == "accepted")
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.legal_unit_observation (batch_id, siren, outcome, legal_form, activity_code,
                                                              administrative_state, created_on, closed_on, headquarters_siret)
                VALUES (@BatchId, @Siren, @Outcome, @LegalForm, @ActivityCode, @AdministrativeState,
                        CAST(@CreatedOn AS date), CAST(@ClosedOn AS date), @HeadquartersSiret)
                """, new
            {
                accepted.BatchId,
                result.Siren,
                result.Outcome,
                LegalForm = company?.NatureJuridique,
                ActivityCode = company?.ActivitePrincipale,
                AdministrativeState = company?.EtatAdministratif,
                CreatedOn = company?.DateCreation?.ToDateTime(TimeOnly.MinValue),
                ClosedOn = company?.DateFermeture?.ToDateTime(TimeOnly.MinValue),
                HeadquartersSiret = company?.SiretSiege
            }, transaction, cancellationToken: token));
        }

        return accepted;
    }
}
