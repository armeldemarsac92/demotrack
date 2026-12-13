using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class AssemblyHearingIdentityProjection
{
    private const string Method = "reviewed_assembly_hearing_split";
    private const int Version = 1;

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string? reportKey, CancellationToken token)
    {
        if (source != AssembleeHearingConnector.Source || reportKey is "")
            return;

        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
            cancellationToken: token));
        var reports = await connection.QuerySingleAsync<string[]>(new CommandDefinition(ReadCurrentReports,
            new { source, reportKey, Method, Version }, transaction, cancellationToken: token));
        if (reports.Length == 0)
            return;

        var parameters = new { source, reports, Method, Version };
        var candidates = (await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            parameters, transaction, cancellationToken: token))).AsList();
        var previousClaimants = await connection.QueryAsync<Guid>(new CommandDefinition(ReadPreviousClaimants,
            parameters, transaction, cancellationToken: token));
        var claimants = previousClaimants.Union(candidates.Select(candidate => candidate.ClaimantId)).ToArray();
        // Each reviewed successor can join the anchor independently. Multiple roles for the same person are one endpoint.
        var competitionScopes = candidates.ToDictionary(candidate => (candidate.ClaimObservationId, candidate.DecisionObservationId),
            candidate => (string?)candidate.SubjectId.ToString());
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, claimants, candidates, token,
            competitionScopes, reviseUnfingerprintedProofs: false);
    }

    private const string ReadCurrentReports = """
        SELECT ARRAY(
            SELECT accepted.scope
            FROM ingestion.source_scope AS accepted
            JOIN knowledge.scope_projection AS published USING (source, scope, revision)
            WHERE accepted.source = @source AND (accepted.scope = @reportKey OR (@reportKey::text IS NULL AND accepted.scope IN (
                SELECT edition.publication_scope
                FROM knowledge.identity_candidate AS decision
                JOIN ingestion.observation AS role ON role.id = decision.claim_observation_id
                JOIN ingestion.batch AS edition ON edition.id = role.batch_id
                WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state <> 'superseded'
                  AND edition.source = @source
            )))
        );
        """;

    private const string ReadPreviousClaimants = """
        SELECT DISTINCT decision.claimant_id
        FROM knowledge.identity_candidate AS decision
        JOIN ingestion.observation AS role ON role.id = decision.claim_observation_id
        JOIN ingestion.batch AS edition ON edition.id = role.batch_id
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state <> 'superseded'
          AND edition.source = @source AND edition.publication_scope = ANY(@reports);
        """;

    private const string ReadCandidates = """
        WITH participants AS MATERIALIZED (
            SELECT DISTINCT ON (parent_observation_id, person_id) requested.report_key, successor.*
            FROM unnest(@reports) AS requested(report_key)
            CROSS JOIN LATERAL knowledge.assembly_hearing_split_successors(requested.report_key, NULL) AS successor
            ORDER BY parent_observation_id, person_id, position_key COLLATE "C"
        ), reviews AS (
            SELECT DISTINCT ON (report_key, parent_key) report_key, parent_key, parent_observation_id,
                   array_agg(person_id ORDER BY person_id) AS participants,
                   (array_agg(person_id) FILTER (WHERE person_key = parent_person_key))[1] AS preferred_anchor
            FROM participants
            GROUP BY report_key, parent_key, parent_observation_id
            HAVING count(*) > 1
            ORDER BY report_key, parent_key, parent_observation_id
        ), groups AS (
            -- Identical groups share one anchor. Skip groups that disagree about shared participants.
            SELECT (array_agg(review.parent_observation_id ORDER BY review.parent_key COLLATE "C"))[1] AS parent_observation_id,
                   CASE WHEN count(DISTINCT review.preferred_anchor) = 1
                        THEN (array_agg(review.preferred_anchor) FILTER (WHERE review.preferred_anchor IS NOT NULL))[1]
                        ELSE review.participants[1]
                   END AS anchor_id
            FROM reviews AS review
            WHERE NOT EXISTS (
                SELECT FROM reviews AS other
                WHERE other.report_key = review.report_key AND other.participants <> review.participants
                  AND other.participants && review.participants
            )
            GROUP BY review.report_key, review.participants
        )
        SELECT anchor.person_id AS ClaimantId, alias.person_id AS SubjectId, anchor.observation_id AS ClaimObservationId,
               alias.observation_id AS DecisionObservationId, anchor.parent_key AS ReferenceId,
               NULL::bigint AS ContradictionObservationId
        FROM groups AS review
        JOIN participants AS anchor USING (parent_observation_id)
        JOIN participants AS alias USING (parent_observation_id)
        WHERE anchor.person_id = review.anchor_id AND anchor.person_id <> alias.person_id
          AND NOT knowledge.assembly_hearing_split_has_competing_anchor(anchor.person_id, alias.person_id);
        """;
}
