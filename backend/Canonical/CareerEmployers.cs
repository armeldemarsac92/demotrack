using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static async Task AttachParliamentaryEmployersAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, List<PositionDetail> positions, CancellationToken token)
    {
        var ids = positions.Where(row => row.AssertionKind == "declaration" && row.PositionKind == "professional")
            .Select(row => row.EvidenceId).ToArray();
        if (ids.Length == 0)
            return;

        var rows = await connection.QueryAsync<ParliamentaryEmployerRow, ParliamentaryEmployerProof,
            (ParliamentaryEmployerRow Employer, ParliamentaryEmployerProof Proof)>(
            new CommandDefinition(ParliamentaryEmployerProofs, new { ids }, transaction, commandTimeout: 2, cancellationToken: token),
            static (employer, proof) => (employer, proof), splitOn: "EvidenceId");
        var matched = rows.ToLookup(row => row.Employer.PositionId);
        for (var index = 0; index < positions.Count; index++)
        {
            var group = matched[positions[index].EvidenceId];
            var actor = group.SingleOrDefault(row => !row.Employer.IsMandate);
            var mandate = group.SingleOrDefault(row => row.Employer.IsMandate);
            if (actor.Proof?.SourceReference is not null && mandate.Proof?.SourceReference is not null)
                positions[index] = positions[index] with
                {
                    ParliamentaryEmployer = new(actor.Employer.Id, actor.Employer.Name, actor.Employer.Chamber,
                        actor.Proof, mandate.Proof)
                };
        }
    }

    // The active employment view owns the identity and mandate qualification.
    // Expand it only once when this page contains a candidate parliamentary job.
    private const string ParliamentaryEmployerProofs = """
        WITH requested AS MATERIALIZED (
            SELECT array_agg(observation_id) AS ids
            FROM ingestion.position_observation
            WHERE observation_id = ANY(@ids) AND read_model.parliamentary_job(title)
            HAVING count(*) > 0
        ), matched AS MATERIALIZED (
            SELECT employment.observation_id, elected.entity_id, elected.display_name, employment.chamber,
                   employment.employer_observation_id, employment.employer_position_observation_id
            FROM requested
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.graph_employments() AS job
                WHERE job.observation_id = ANY(requested.ids) OFFSET 0
            ) AS employment
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.person_id) AS worker
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.employer_person_id) AS elected
            WHERE worker.kind = 'person' AND elected.kind = 'person' AND worker.entity_id <> elected.entity_id
        )
        SELECT employment.observation_id AS PositionId, employment.entity_id AS Id,
               employment.display_name AS Name, employment.chamber, piece.is_mandate AS IsMandate,
               proof.id AS EvidenceId, proof.source, proof.revision, proof.assertion_kind AS AssertionKind,
               proof.external_id AS ObservationKey, proof.locator, document.producer, document.title AS Document,
               document.url AS DocumentUrl, document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.license,
               read_model.position_references(proof.id, proof.document_references) AS OtherReferences,
               proof.observed_on::text AS ObservedOn, document.published_on::text AS PublishedOn, document.collected_at AS CollectedAt,
               mandate.title,
               CASE mandate.effective_from_precision
                   WHEN 'year' THEN to_char(mandate.effective_from, 'YYYY')
                   WHEN 'month' THEN to_char(mandate.effective_from, 'YYYY-MM')
                   WHEN 'second' THEN mandate.effective_from::text || 'T' || right(mandate.effective_from_raw, 8)
                   ELSE mandate.effective_from::text END AS EffectiveFrom,
               coalesce(mandate.effective_from_precision, CASE WHEN mandate.effective_from IS NOT NULL THEN 'day' END) AS EffectiveFromPrecision,
               CASE mandate.effective_to_precision
                   WHEN 'year' THEN to_char(mandate.effective_to, 'YYYY')
                   WHEN 'month' THEN to_char(mandate.effective_to, 'YYYY-MM')
                   WHEN 'second' THEN mandate.effective_to::text || 'T' || right(mandate.effective_to_raw, 8)
                   ELSE mandate.effective_to::text END AS EffectiveTo,
               coalesce(mandate.effective_to_precision, CASE WHEN mandate.effective_to IS NOT NULL THEN 'day' END) AS EffectiveToPrecision
        FROM matched AS employment
        CROSS JOIN LATERAL (VALUES (employment.employer_observation_id, false),
                                   (employment.employer_position_observation_id, true)) AS piece(id, is_mandate)
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.graph_proof_document WHERE id = piece.id LIMIT 1
        ) AS proof
        JOIN ingestion.document AS document ON (document.source, document.id) = (proof.source, proof.document_id)
        LEFT JOIN ingestion.position_observation AS mandate ON piece.is_mandate AND mandate.observation_id = proof.id
        """;

    private sealed record ParliamentaryEmployerRow(long PositionId, Guid Id, string Name, string Chamber, bool IsMandate);

    private sealed record ParliamentaryEmployer(Guid Id, string Name, string Chamber,
        ParliamentaryEmployerProof Actor, ParliamentaryEmployerProof Mandate);

    private sealed record ParliamentaryEmployerProof(long EvidenceId, string Source, long Revision, string AssertionKind,
        string ObservationKey, string Locator, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, string License, Array OtherReferences, string? ObservedOn,
        string? PublishedOn, DateTime CollectedAt, string? Title, string? EffectiveFrom, string? EffectiveFromPrecision,
        string? EffectiveTo, string? EffectiveToPrecision)
    {
        public string? SourceReference => Reference(CanonicalDeclaredCollaborations.ProofKind, Source, Revision, ObservationKey);
    }
}
