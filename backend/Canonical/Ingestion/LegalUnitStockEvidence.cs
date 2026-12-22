using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// Translate the durable records of the directory connector into evidence for
// the shared request policy. Historical withdrawal keys also apply before the
// first receipt exists; once captured, the canonical pieces and aliases apply.
internal sealed class LegalUnitStockEvidence(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    internal const string RequestKind = EntrepriseConnector.Source;
    private const string SearchUrl = "https://recherche-entreprises.api.gouv.fr/search?q=";
    private CommandDefinition Command(string sql, object args) => new(sql, args, transaction, cancellationToken: token);

    internal sealed record Capture(string Siren, string Outcome, DateTime CollectedAt, string Url,
        bool HasPublicObservation, bool DocumentWithdrawn, bool ObservationWithdrawn);
    internal sealed record Evidence(Capture? Capture, bool LegacyWithdrawn);
    private sealed record RetiredKey(string Scope, string ExternalId);

    internal async Task<Dictionary<string, Evidence>> ReadAsync(string[] keys)
    {
        if (keys.Length == 0)
            return new(StringComparer.Ordinal);

        var captures = (await connection.QueryAsync<Capture>(Command("""
            SELECT unit.siren AS "Siren", unit.outcome AS "Outcome", doc.collected_at AS "CollectedAt", doc.url AS "Url",
                EXISTS (SELECT FROM ingestion.public_observation published WHERE published.batch_id = batch.id) AS "HasPublicObservation",
                EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = doc.id) AS "DocumentWithdrawn",
                EXISTS (
                    SELECT FROM ingestion.observation proof WHERE proof.batch_id = batch.id AND proof.kind = 'organization' AND (
                        EXISTS (SELECT FROM ingestion.withdrawal withdrawn
                            WHERE withdrawn.source = batch.source AND withdrawn.scope = 'observation'
                                AND withdrawn.external_id IN (proof.external_id, proof.source_record_id))
                        OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key alias
                            JOIN ingestion.withdrawal withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
                                (batch.source, alias.scope, alias.external_id)
                            WHERE alias.observation_id = proof.id)
                        OR EXISTS (SELECT FROM ingestion.observation_document linked
                            JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                            WHERE linked.observation_id = proof.id)
                    )) AS "ObservationWithdrawn"
            FROM ingestion.source_scope accepted
            JOIN ingestion.batch batch ON (batch.source, batch.publication_scope, batch.revision) =
                (accepted.source, accepted.scope, accepted.revision)
            JOIN ingestion.legal_unit_observation unit ON (unit.batch_id, unit.siren) = (batch.id, accepted.scope)
            JOIN ingestion.document doc ON doc.id = batch.document_id
            WHERE accepted.source = @RequestKind AND accepted.scope = ANY(@keys)
            """, new { RequestKind, keys }))).Where(capture => capture.Url == SearchUrl + capture.Siren)
            .ToDictionary(capture => capture.Siren, StringComparer.Ordinal);

        var observationKeys = keys.ToDictionary(siren => "entreprises:siren:" + siren, StringComparer.Ordinal);
        var documentKeys = keys.ToDictionary(siren => "annuaire:siren:" + siren, StringComparer.Ordinal);
        var withdrawals = await connection.QueryAsync<RetiredKey>(Command("""
            SELECT scope AS "Scope", external_id AS "ExternalId" FROM ingestion.withdrawal
            WHERE source = @RequestKind AND ((scope = 'observation' AND external_id = ANY(@observationKeys))
                OR (scope = 'document' AND external_id = ANY(@documentKeys)))
            """, new { RequestKind, observationKeys = observationKeys.Keys.ToArray(), documentKeys = documentKeys.Keys.ToArray() }));
        var retired = withdrawals.Select(key => key.Scope == "observation"
            ? observationKeys[key.ExternalId] : documentKeys[key.ExternalId]).ToHashSet(StringComparer.Ordinal);

        return keys.ToDictionary(key => key, key => new Evidence(captures.GetValueOrDefault(key), retired.Contains(key)),
            StringComparer.Ordinal);
    }
}
