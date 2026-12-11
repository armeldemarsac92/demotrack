using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CollectedPublicContract(ObservationDocument Document, PublicContractObservation Contract);

internal sealed record PublicContractObservation(
    ObservationEvidence Evidence, string ContractKey, string VersionKey, string MarketId, ProcurementParty Buyer,
    string? Provider, string? Nature, string? Subject, string? Cpv, string? Procedure, DateOnly? NotificationDate,
    DateOnly? PublicationDate, decimal? Amount, int? DurationMonths, IReadOnlyList<ProcurementParty> Holders,
    IReadOnlyList<ProcurementModification> Modifications) : Observation(Evidence);

internal sealed record ProcurementParty(
    string IdentifierType, string Identifier, bool IdentifierValid, string? Siren, string? Siret, string Locator);

internal sealed record ProcurementModification(
    string Key, int Number, string Locator, DateOnly? NotificationDate, DateOnly? PublicationDate, decimal? Amount,
    int? DurationMonths, IReadOnlyList<ProcurementParty> Holders);

internal sealed class DecpObservations(DecpConnector connector)
{
    public async IAsyncEnumerable<CollectedPublicContract> ReadAsync(string period,
        [EnumeratorCancellation] CancellationToken token, Action<int, int>? reportCounts = null)
    {
        ObservationDocument? document = null;
        await foreach (var record in connector.ReadAsync(period, token, reportCounts: reportCounts))
        {
            document ??= ReadDocument(period, record.Document);
            var marketHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(record.MarketId)));
            var contractKey = $"decp:contract:{record.BuyerSiret}:{marketHash}";
            var versionKey = $"{contractKey}:{record.VersionHash}";
            var evidence = new ObservationEvidence($"{versionKey}:{period}:{record.Locator}", record.Locator,
                "official_record", ObservedOn: null, [], SourceRecordId: contractKey);
            var buyer = Party("SIRET", record.BuyerSiret, record.BuyerIdentifierValid, record.Locator + ".acheteur.id");
            var modifications = record.Modifications.Select(entry => new ProcurementModification(
                $"{versionKey}:{entry.Locator[record.Locator.Length..]}", entry.Id, entry.Locator,
                entry.DateNotification, entry.DatePublication, entry.Montant, entry.DureeMois,
                entry.Titulaires.Select(Holder).ToArray())).ToArray();

            yield return new CollectedPublicContract(document, new PublicContractObservation(
                evidence, contractKey, versionKey, record.MarketId, buyer, record.Provider, record.Nature, record.Objet,
                record.CodeCpv, record.Procedure, record.DateNotification, record.DatePublication, record.Montant,
                record.DureeMois, record.Titulaires.Select(Holder).ToArray(), modifications));
        }
    }

    private static ObservationDocument ReadDocument(string period, SourceDocument source)
    {
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(source.PublishedAt, CultureInfo.InvariantCulture, styles, out var updatedAt))
        {
            throw new InvalidDataException("La date de dernière modification de l’archive DECP est absente ou invalide.");
        }

        var collectedAt = DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture, styles);
        var edition = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        return new ObservationDocument($"archive:decp:{period}", $"{source.ExternalId}:{edition}:{source.Sha256}",
            source.Producer, source.Title, source.Url, source.License, collectedAt, PublishedOn: null, source.Sha256,
            updatedAt);
    }

    private static ProcurementParty Holder(DecpTitulaire holder) =>
        Party(holder.TypeIdentifiant, holder.Id, holder.IdentifierValid, holder.Locator);

    private static ProcurementParty Party(string type, string identifier, bool valid, string locator) => new(
        type, identifier, valid, valid && type is "SIREN" or "SIRET" ? identifier[..9] : null,
        valid && type == "SIRET" ? identifier : null, locator);
}
