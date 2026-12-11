using System.Globalization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed partial class SnapshotStore
{
    private static async Task ValidateRecusalArchiveReplacementAsync(ObservationSnapshot snapshot, Coverage current,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var incoming = ReadRecusalArchiveEdition(snapshot.Document.Version, snapshot.Document.ProviderUpdatedAt?.UtcDateTime);
        var previous = ReadRecusalArchiveEdition(current.Version, current.ProviderUpdatedAt);
        if (snapshot.EditionOrder != incoming.StockOrder || incoming.RegisterUpdatedAt is null ||
            incoming.StockOrder < previous.StockOrder || incoming.Rules < previous.Rules ||
            incoming.RegisterUpdatedAt < previous.RegisterUpdatedAt)
            throw new InvalidDataException("Le stock des déports ou son registre est antérieur à la version validée.");

        if (incoming.RegisterUpdatedAt == previous.RegisterUpdatedAt && incoming.RegisterDigest != previous.RegisterDigest)
            throw new InvalidDataException("Le contenu du registre des déports diffère pour une même date de mise à jour.");

        if (incoming == previous)
            throw new InvalidDataException("Le résultat du rapprochement des déports diffère pour les mêmes sources et règles.");

        var recusal = snapshot.Observations.OfType<RecusalObservation>().ToArray();
        var incomplete = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.recusal_observation AS former
                CROSS JOIN LATERAL ingestion.public_observation_by_id(former.observation_id) AS valid
                WHERE former.batch_id = @previousBatch
                  AND EXISTS (
                      SELECT FROM read_model.prevention_proof AS proof
                      JOIN ingestion.recusal_observation AS registry ON registry.observation_id = proof.id
                      WHERE proof.source = 'recusals'
                        AND (registry.act_number, registry.signed_on) = (former.act_number, former.signed_on)
                        AND (@legacyArchive OR registry.reference_url = ANY(valid.document_references))
                  )
                  AND NOT EXISTS (
                      SELECT FROM unnest(@decreeNumbers, @signatureDates) AS present(number, signed_on)
                      WHERE (present.number, present.signed_on) = (former.act_number, former.signed_on)
                  )
            )
            """, new
        {
            previousBatch = current.BatchId,
            legacyArchive = previous.Rules == 1,
            decreeNumbers = recusal.Select(item => item.ActNumber).ToArray(),
            signatureDates = recusal.Select(item => item.SignedOn).ToArray()
        }, transaction, cancellationToken: token));
        if (incomplete)
            throw new InvalidDataException("Le stock ne permet pas de confirmer tous les articles déjà vérifiés présents au registre.");
    }

    private static RecusalArchiveEdition ReadRecusalArchiveEdition(string version, DateTime? registerUpdatedAt)
    {
        var fields = version.Split(':');
        if (JorfConnector.TryStockEditionOrder(fields[0], out var stockOrder))
        {
            if (fields.Length == 1)
                return new RecusalArchiveEdition(stockOrder, 1, null, null);
            if (fields is [_, "rules", var revision, { Length: 64 } digest] && digest.All(Uri.IsHexDigit) &&
                int.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var rules) &&
                rules >= 2 && registerUpdatedAt is not null)
                return new RecusalArchiveEdition(stockOrder, rules, registerUpdatedAt, digest);
        }

        throw new InvalidDataException("La version du stock ou du registre des déports est invalide.");
    }

    private sealed record RecusalArchiveEdition(DateTime StockOrder, int Rules, DateTime? RegisterUpdatedAt, string? RegisterDigest);
}
