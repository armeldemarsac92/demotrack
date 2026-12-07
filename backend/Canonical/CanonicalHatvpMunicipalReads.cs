using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalHatvpMunicipalReads
{
    public static async Task AttachAsync(NpgsqlConnection connection, List<CanonicalReads.PositionDetail> positions,
        CancellationToken token)
    {
        var ids = positions.Where(position => position.Source == "hatvp" && position.PositionKind == "public_mandate")
            .Select(position => position.EvidenceId).ToArray();
        if (ids.Length == 0)
            return;

        var rows = await connection.QueryAsync<MunicipalMandateRow, MunicipalSource, (MunicipalMandateRow Mandate, MunicipalSource Source)>(
            new CommandDefinition(ProofSql, new { ids }, commandTimeout: 2, cancellationToken: token),
            static (mandate, source) => (mandate, source), splitOn: "DocumentKey");
        var proofs = rows.GroupBy(row => row.Mandate.PositionObservationId).ToDictionary(group => group.Key, group =>
        {
            var mandate = group.First().Mandate;
            return new MunicipalMandate(mandate.MunicipalityCode, mandate.MunicipalityCodeLocator, mandate.MunicipalityNameLocator,
                mandate.Siren, mandate.LegalUnitId, mandate.CheckedAt, group.Select(row => row.Source).ToArray());
        });
        for (var index = 0; index < positions.Count; index++)
        {
            if (proofs.TryGetValue(positions[index].EvidenceId, out var proof))
                positions[index] = positions[index] with { MunicipalMandate = proof };
        }
    }

    private const string ProofSql = """
        WITH matched AS MATERIALIZED (
            SELECT mandate.* FROM unnest(@ids) AS requested(id)
            JOIN LATERAL (
                SELECT * FROM read_model.hatvp_municipal_mandate WHERE position_observation_id = requested.id LIMIT 1
            ) AS mandate ON true
        )
        SELECT mandate.position_observation_id AS PositionObservationId, mandate.municipality_code AS MunicipalityCode,
               mandate.municipality_code_locator AS MunicipalityCodeLocator, mandate.municipality_name_locator AS MunicipalityNameLocator,
               mandate.siren, mandate.legal_unit_id AS LegalUnitId, mandate.checked_at AS CheckedAt,
               document.external_id AS DocumentKey, document.url AS DocumentUrl, document.sha256 AS DocumentSha256,
               document.producer, document.title AS Document, document.license, document.published_on AS PublishedOn,
               proof.observed_at AS CollectedAt, document.source, proof.locator, proof.nature
        FROM matched AS mandate
        JOIN LATERAL (
            SELECT reference.document_id, reference.locator, reference.nature, reference.observed_at
            FROM ingestion.hatvp_municipal_reference AS reference WHERE reference.position_observation_id = mandate.position_observation_id
            UNION ALL
            SELECT batch.document_id, observation.locator, 'legal-register', registry.collected_at
            FROM ingestion.public_observation AS observation
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
            JOIN ingestion.document AS registry ON registry.id = batch.document_id
            WHERE observation.id = mandate.legal_unit_observation_id
        ) AS proof ON true
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY mandate.position_observation_id, proof.nature
        """;

    internal sealed record MunicipalMandate(string MunicipalityCode, string MunicipalityCodeLocator, string MunicipalityNameLocator,
        string Siren, Guid LegalUnitId, DateTime CheckedAt, MunicipalSource[] Sources);

    internal sealed record MunicipalSource(string DocumentKey, string DocumentUrl, string DocumentSha256, string Producer,
        string Document, string License, DateOnly? PublishedOn, DateTime CollectedAt, string Source, string Locator, string Nature);

    private sealed record MunicipalMandateRow(long PositionObservationId, string MunicipalityCode, string MunicipalityCodeLocator,
        string MunicipalityNameLocator, string Siren, Guid LegalUnitId, DateTime CheckedAt);
}
