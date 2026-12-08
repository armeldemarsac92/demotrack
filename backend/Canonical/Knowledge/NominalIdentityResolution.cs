using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class NominalIdentityResolution
{
    public static async Task ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.resolve.nominal_reference");
        var affected = await connection.ExecuteScalarAsync<int>(new CommandDefinition(Prepare, transaction: transaction,
            cancellationToken: token));
        if (affected == 0)
        {
            return;
        }

        var candidates = await connection.QueryAsync<NominalDocumentCandidate>(new CommandDefinition(ReadCandidates,
            transaction: transaction, cancellationToken: token));
        var evaluated = Evaluate(candidates).ToArray();
        var subjects = evaluated.Select(row => row.Evidence.SubjectId).Distinct().ToArray();
        await connection.ExecuteAsync(new CommandDefinition(Supersede, new { subjects }, transaction,
            cancellationToken: token));
        if (evaluated.Length > 0)
        {
            var parameters = new
            {
                ClaimIds = evaluated.Select(row => row.Evidence.ClaimObservationId).ToArray(),
                DecisionIds = evaluated.Select(row => row.Evidence.DecisionObservationId).ToArray(),
                Claimants = evaluated.Select(row => row.Evidence.ClaimantId).ToArray(),
                Subjects = evaluated.Select(row => row.Evidence.SubjectId).ToArray(),
                References = evaluated.Select(row => row.Evidence.ReferenceId).ToArray(),
                States = evaluated.Select(row => row.Contradiction is null ? "eligible" : "contradicted").ToArray(),
                Contradictions = evaluated.Select(row => row.Contradiction).ToArray()
            };
            await connection.ExecuteAsync(new CommandDefinition(WriteCandidates, parameters, transaction,
                cancellationToken: token));
        }

        await connection.ExecuteAsync(new CommandDefinition(DetermineState, transaction: transaction,
            cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition(RecordTransitions, transaction: transaction,
            cancellationToken: token));
        activity?.SetTag("demotrack.resolution.claimants", affected);
        activity?.SetTag("demotrack.resolution.candidates", evaluated.Length);
    }

    private static IEnumerable<(NominalDocumentCandidate Evidence, long? Contradiction)> Evaluate(
        IEnumerable<NominalDocumentCandidate> candidates)
    {
        foreach (var claim in candidates.GroupBy(candidate => candidate.ClaimObservationId))
        {
            var cessations = claim.Where(candidate => candidate.DecisionKind == "fin_fonctions").ToArray();
            // A directory may cite both the act and its article. Keep the more precise citation.
            var nominations = claim.Where(NominalDocumentRule.Corroborates)
                .OrderByDescending(candidate => candidate.ReferenceId.Contains("JORFARTI", StringComparison.Ordinal))
                .DistinctBy(candidate => candidate.DecisionObservationId);
            foreach (var nomination in nominations)
            {
                var contradiction = cessations.Where(candidate =>
                    NominalDocumentRule.Contradicts(candidate, nomination.EffectiveOn!.Value))
                    .OrderBy(candidate => candidate.DecisionObservationId).FirstOrDefault();
                yield return (nomination, contradiction?.DecisionObservationId);
            }
        }
    }

    private const string Prepare = """
        CREATE TEMP TABLE nominal_affected_claimant (id uuid PRIMARY KEY) ON COMMIT DROP;
        CREATE TEMP TABLE nominal_affected_identity (id uuid PRIMARY KEY) ON COMMIT DROP;

        INSERT INTO nominal_affected_claimant (id)
        SELECT claim.claimant_id
        FROM nominal_changed_reference AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.reference_id = changed.id
        UNION
        SELECT claim.claimant_id
        FROM nominal_changed_name AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.normalized_name = changed.name
        UNION
        SELECT candidate.claimant_id
        FROM nominal_changed_reference AS changed
        JOIN knowledge.identity_candidate AS candidate ON candidate.reference_id = changed.id
        WHERE candidate.state <> 'superseded';

        SELECT count(*)::integer FROM nominal_affected_claimant AS affected
        WHERE EXISTS (SELECT FROM read_model.projected_nominal_decision)
           OR EXISTS (
               SELECT FROM knowledge.identity_candidate AS candidate
               WHERE candidate.claimant_id = affected.id AND candidate.state <> 'superseded'
           )
        """;

    private const string ReadCandidates = """
        WITH claims AS MATERIALIZED (
            SELECT claim.observation_id, claim.reference_id, claim.claimant_id, claim.normalized_name, claim.source,
                   claimant.display_name AS claimant_name, organization.display_name AS organization_name,
                   assignment.title, assignment.observed_on,
                   CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_from END AS claimed_start,
                   CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_to END AS claimed_end
            FROM nominal_affected_claimant AS affected
            JOIN knowledge.identity_reference_claim AS claim ON claim.claimant_id = affected.id
            CROSS JOIN LATERAL (
                SELECT organization_id, title, observed_on, temporal_status, effective_from, effective_to
                FROM read_model.position
                WHERE observation_id = claim.observation_id LIMIT 1
            ) AS assignment
            CROSS JOIN LATERAL (
                SELECT display_name FROM read_model.identity WHERE entity_id = claim.claimant_id LIMIT 1
            ) AS claimant
            CROSS JOIN LATERAL (
                SELECT display_name FROM read_model.identity WHERE entity_id = assignment.organization_id LIMIT 1
            ) AS organization
            WHERE claim.rule_version = 2
        ), claims_and_decisions AS (
            SELECT claim.*, target.observation_id AS decision_id, claim.reference_id AS citation
            FROM claims AS claim
            JOIN LATERAL (
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE text_id = claim.reference_id AND normalized_name = claim.normalized_name
                UNION ALL
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE article_id = claim.reference_id AND normalized_name = claim.normalized_name
                UNION ALL
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE text_id = split_part(claim.reference_id, '#', 1)
                  AND article_id = split_part(claim.reference_id, '#', 2)
                  AND article_id <> '' AND normalized_name = claim.normalized_name
            ) AS target ON true
            UNION ALL
            SELECT claim.*, target.observation_id, ''
            FROM claims AS claim
            JOIN read_model.projected_nominal_decision AS target ON target.normalized_name = claim.normalized_name
            JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = target.observation_id
            WHERE detail.decision_kind = 'fin_fonctions' AND detail.effective_on <= claim.observed_on
        )
        SELECT DISTINCT claim.claimant_id AS ClaimantId, decision.subject_id AS SubjectId,
               claim.observation_id AS ClaimObservationId, decision.observation_id AS DecisionObservationId,
               claim.citation AS ReferenceId, claim.claimant_name AS ClaimantName, decision.subject_name AS SubjectName,
               claim.title AS ClaimedRole, claim.organization_name AS ClaimedOrganization, claim.observed_on AS ObservedOn,
               decision.decision_kind AS DecisionKind, decision.excerpt, decision.published_on AS PublishedOn,
               decision.effective_on AS EffectiveOn, claim.claimed_start AS ClaimedStart, claim.claimed_end AS ClaimedEnd
        FROM claims_and_decisions AS claim
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision WHERE observation_id = claim.decision_id LIMIT 1
        ) AS decision
        WHERE claim.source <> decision.source AND claim.claimant_id <> decision.subject_id
        """;

    private const string Supersede = """
        INSERT INTO nominal_affected_identity (id)
        SELECT id FROM nominal_affected_claimant
        UNION
        SELECT candidate.subject_id
        FROM knowledge.identity_candidate AS candidate
        JOIN nominal_affected_claimant AS affected ON affected.id = candidate.claimant_id
        WHERE candidate.state <> 'superseded'
        UNION SELECT unnest(@subjects);

        CREATE TEMP TABLE nominal_previous_candidate ON COMMIT DROP AS
        SELECT claim_observation_id, decision_observation_id, rule_version, state, contradiction_observation_id
        FROM knowledge.identity_candidate
        WHERE claimant_id IN (SELECT id FROM nominal_affected_identity)
           OR subject_id IN (SELECT id FROM nominal_affected_identity);

        UPDATE knowledge.identity_candidate AS candidate
        SET state = 'superseded', contradiction_observation_id = NULL, evaluated_at = clock_timestamp()
        FROM nominal_affected_claimant AS affected
        WHERE candidate.claimant_id = affected.id AND candidate.state <> 'superseded';
        """;

    private const string WriteCandidates = """
        INSERT INTO knowledge.identity_candidate (
            claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state,
            contradiction_observation_id, rule_version)
        SELECT evidence.*, 2
        FROM unnest(@ClaimIds, @DecisionIds, @Claimants, @Subjects, @References, @States, @Contradictions::bigint[]) AS evidence
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version) DO UPDATE
        SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id,
            contradiction_observation_id = EXCLUDED.contradiction_observation_id, evaluated_at = clock_timestamp()
        """;

    private const string DetermineState = """
        WITH affected_candidates AS (
            SELECT candidate.*
            FROM knowledge.identity_candidate AS candidate
            WHERE candidate.rule_version = 2 AND candidate.state IN ('eligible', 'confirmed', 'ambiguous')
              AND (candidate.claimant_id IN (SELECT id FROM nominal_affected_identity)
                OR candidate.subject_id IN (SELECT id FROM nominal_affected_identity))
        ), resolutions AS (
            SELECT candidate.claim_observation_id, candidate.decision_observation_id, candidate.rule_version,
                   CASE WHEN EXISTS (
                       SELECT FROM knowledge.identity_candidate AS other
                       WHERE other.rule_version = candidate.rule_version
                         AND other.state IN ('eligible', 'confirmed', 'ambiguous') AND (
                           (other.claimant_id = candidate.claimant_id AND other.subject_id <> candidate.subject_id)
                           OR (other.subject_id = candidate.subject_id AND other.claimant_id <> candidate.claimant_id)
                           OR other.claimant_id = candidate.subject_id OR other.subject_id = candidate.claimant_id)
                   ) THEN 'ambiguous' ELSE 'confirmed' END AS state
            FROM affected_candidates AS candidate
        )
        UPDATE knowledge.identity_candidate AS candidate SET state = resolution.state, evaluated_at = clock_timestamp()
        FROM resolutions AS resolution
        WHERE candidate.claim_observation_id = resolution.claim_observation_id
          AND candidate.decision_observation_id = resolution.decision_observation_id
          AND candidate.rule_version = resolution.rule_version AND candidate.state <> resolution.state;
        """;

    private const string RecordTransitions = """
        INSERT INTO knowledge.identity_resolution_transition (
            claim_observation_id, decision_observation_id, rule_version, previous_state, current_state,
            contradiction_observation_id)
        SELECT candidate.claim_observation_id, candidate.decision_observation_id, candidate.rule_version,
               previous.state, candidate.state, candidate.contradiction_observation_id
        FROM knowledge.identity_candidate AS candidate
        LEFT JOIN nominal_previous_candidate AS previous USING (claim_observation_id, decision_observation_id, rule_version)
        WHERE (candidate.claimant_id IN (SELECT id FROM nominal_affected_identity)
            OR candidate.subject_id IN (SELECT id FROM nominal_affected_identity))
          AND (candidate.state IS DISTINCT FROM previous.state
            OR candidate.contradiction_observation_id IS DISTINCT FROM previous.contradiction_observation_id)
        """;
}
