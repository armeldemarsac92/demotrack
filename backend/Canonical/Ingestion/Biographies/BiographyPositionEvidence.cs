using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

// Each accepted rectification retains the evidence of the preceding exercise.
// Historical passages and their permissions must follow the same chain.
internal sealed record BiographyPositionEvidence(PositionRelationCandidate[] Candidates, DocumentApproval[] Approvals,
    long[] Observations, BiographyNoticeInput[] Inputs, int[][] PassageCounts)
{
    private sealed class ChainPiece
    {
        public long CandidateId { get; init; }
        public long ObservationId { get; init; }
        public bool HasPrevious { get; init; }
        public long? DocumentId { get; init; }
        public string? Sha256 { get; init; }
        public string? InputSha256 { get; init; }
        public string? Input { get; init; }
        public int[]? Passages { get; init; }
    }

    internal bool Permitted(IConfiguration configuration, string source) =>
        Inputs.All(input => BiographyCapture.Permitted(configuration, source, input));

    internal static async Task<BiographyPositionEvidence?> ReadAsync(NpgsqlConnection db, string source,
        BiographyNoticeInput current, PriorPosition[] history, CancellationToken token)
    {
        var chains = (await db.QueryAsync<ChainPiece>(new CommandDefinition("""
            WITH RECURSIVE chain AS (
                SELECT id AS candidate_id, id AS observation_id, 0 AS depth FROM unnest(@observations) id
                UNION ALL
                SELECT c.candidate_id, r.previous_id, c.depth + 1
                FROM chain c JOIN ingestion.active_position_revision v ON v.observation_id = c.observation_id
                JOIN knowledge.position_relation r ON r.id = v.relation_id
                WHERE r.previous_id < c.observation_id AND r.verdict = 'rectification' AND r.reason IS NULL
            )
            SELECT c.candidate_id AS CandidateId, c.observation_id AS ObservationId,
                v.observation_id IS NOT NULL AS HasPrevious,
                d.id AS DocumentId, d.sha256, d.input_sha256 AS InputSha256, d.analysis_input::text AS Input,
                a.approved_passages AS Passages
            FROM chain c
            LEFT JOIN ingestion.active_position_revision v ON v.observation_id = c.observation_id
            LEFT JOIN knowledge.position_relation r ON r.id = v.relation_id
            LEFT JOIN ingestion.public_observation o ON o.id = c.observation_id
            LEFT JOIN ingestion.batch b ON b.id = o.batch_id
            LEFT JOIN ingestion.observation_document l ON l.observation_id = o.id
            LEFT JOIN ingestion.available_document_reading d ON d.id = l.document_id AND d.source = @source
                AND b.source = @source AND (v.observation_id IS NULL OR r.document_id = d.id)
            LEFT JOIN ingestion.biography_approval a ON a.observation_id = o.id
            ORDER BY c.candidate_id, c.depth DESC
            """, new { source, observations = history.Select(p => p.ObservationId).ToArray() }, cancellationToken: token)))
            .ToLookup(p => p.CandidateId);

        var candidates = new List<PositionRelationCandidate>();
        var approvals = new List<DocumentApproval>();
        var observations = new List<long>();
        var inputs = new List<BiographyNoticeInput>();
        var counts = new List<int[]>();
        foreach (var prior in history)
        {
            // Present the initial evidence first, then its rectifications in order.
            var chain = chains[prior.ObservationId].ToArray();
            if (chain.Length == 0 || chain[0].HasPrevious || chain[^1].ObservationId != prior.ObservationId)
                return null;
            var passages = new List<string>();
            var titles = new List<int>();
            var pieceCounts = new List<int>();
            foreach (var piece in chain)
            {
                if (piece.DocumentId is not { } id || piece.Sha256 is not { } sha || piece.InputSha256 is not { } inputSha ||
                    piece.Input is null || piece.Passages is not { Length: > 0 } selected ||
                    JsonSerializer.Deserialize<BiographyNoticeInput>(piece.Input) is not { } input ||
                    input.Sha256 != sha || input.Subject != current.Subject || input.BiographyId != current.BiographyId ||
                    selected.Any(n => n < 1 || n > input.Passages.Length))
                    return null;
                var approval = new DocumentApproval(id, sha, inputSha);
                if (piece.ObservationId == prior.ObservationId && approval != prior.Approval)
                    return null;
                var approved = selected.Append(1).Distinct().Order().Select(n => input.Passages[n - 1]).ToArray();
                titles.Add(passages.Count + 1);
                passages.AddRange(approved);
                pieceCounts.Add(approved.Length);
                approvals.Add(approval);
                observations.Add(piece.ObservationId);
                inputs.Add(input);
            }
            candidates.Add(new(candidates.Count + 1, prior.Title, prior.Organization, prior.Start, prior.End, passages.ToArray())
            { Titles = titles.ToArray() });
            counts.Add(pieceCounts.ToArray());
        }
        return new(candidates.ToArray(), approvals.ToArray(), observations.ToArray(), inputs.ToArray(), counts.ToArray());
    }
}
